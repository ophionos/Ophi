import type { RequestEvent } from '@sveltejs/kit';
import type { Handle } from '@sveltejs/kit/hooks';

// Headers a client could use to claim a different origin address or scheme. The API trusts
// X-Forwarded-For from this proxy (ForwardedHeaders:KnownIPNetworks) and keys its per-IP rate
// limits on the result, so passing a client-supplied value through would let the client pick
// its own rate-limit partition. Drop them all and set X-Forwarded-For ourselves.
const CLIENT_FORWARDING_HEADERS = [
	'forwarded',
	'x-forwarded-for',
	'x-forwarded-host',
	'x-forwarded-proto',
	'x-real-ip'
];

// Headers about the client's connection to us, not ours to the API. fetch() rejects some of them
// (a request with "Expect" or "Upgrade" became a 500) and sets the length of the body itself.
const CONNECTION_HEADERS = [
	'connection',
	'content-length',
	'expect',
	'keep-alive',
	'proxy-connection',
	'te',
	'trailer',
	'transfer-encoding',
	'upgrade'
];

// Page responses only; API responses carry the API's own SecurityHeadersMiddleware set. The CSP of
// pages comes from SvelteKit (`csp` in vite.config.ts), which adds the nonce.
const PAGE_SECURITY_HEADERS: Record<string, string> = {
	'X-Frame-Options': 'DENY',
	'X-Content-Type-Options': 'nosniff',
	'Referrer-Policy': 'strict-origin-when-cross-origin'
};

// Time to the response headers only, so event streams and slow downloads are not cut.
const HEADERS_TIMEOUT_MS = 30_000;
const SLOW_HEADERS_TIMEOUT_MS = 5 * 60_000;
// Uploads, whole-account reads, and calls that load a store page before they answer.
const SLOW_ROUTES =
	/^\/api\/v1\/(account\/backup|products\/import|stores\/(import|detect|test)|products\/[^/]+\/urls\/[^/]+\/challenge)$/;

/** The body in the shape `lib/api/client.ts` reads. */
function failure(status: number, error: string, message: string): Response {
	return Response.json({ error, message }, { status });
}

/**
 * The client's body, passed on as it arrives. fetch() cancels it when the API answers without
 * reading it all, and adapter-node's cancel destroys the client's socket, so the answer would be
 * lost: read the rest and drop it instead.
 */
function forwardBody(source: ReadableStream<Uint8Array>, onError: (error: unknown) => void) {
	const reader = source.getReader();
	let cancelled = false;
	return new ReadableStream<Uint8Array>({
		async pull(controller) {
			try {
				const { done, value } = await reader.read();
				if (cancelled) return;
				if (done) controller.close();
				else controller.enqueue(value);
			} catch (error) {
				onError(error);
				throw error;
			}
		},
		cancel() {
			cancelled = true;
			void (async () => {
				while (!(await reader.read()).done);
			})().catch(() => {});
		}
	});
}

function tryGetClientAddress(event: RequestEvent): string | undefined {
	try {
		return event.getClientAddress();
	} catch {
		return undefined;
	}
}

export function createHandle(apiUrl: string): Handle {
	return async ({ event, resolve }) => {
		if (event.url.pathname.startsWith('/api/')) {
			const targetUrl = `${apiUrl}${event.url.pathname}${event.url.search}`;

			const headers = new Headers(event.request.headers);
			headers.delete('host');
			for (const name of [...CLIENT_FORWARDING_HEADERS, ...CONNECTION_HEADERS]) headers.delete(name);
			const clientAddress = tryGetClientAddress(event);
			if (clientAddress) headers.set('x-forwarded-for', clientAddress);

			// The API would compress and fetch() would decompress again, for nothing.
			headers.set('accept-encoding', 'identity');

			const { method, body: source } = event.request;
			let bodyError: unknown;
			const body =
				source && method !== 'GET' && method !== 'HEAD'
					? forwardBody(source, (error) => (bodyError = error))
					: undefined;

			const timeout = new AbortController();
			const timer = setTimeout(
				() => timeout.abort(),
				SLOW_ROUTES.test(event.url.pathname) ? SLOW_HEADERS_TIMEOUT_MS : HEADERS_TIMEOUT_MS
			);
			let response: Response;
			try {
				response = await fetch(targetUrl, {
					method,
					headers,
					body,
					signal: timeout.signal,
					// Required for a streamed body; the DOM types do not have it.
					...(body && { duplex: 'half' })
				});
			} catch (error) {
				// adapter-node fails the body stream with a 413 past BODY_SIZE_LIMIT.
				if ((bodyError as { status?: number } | undefined)?.status === 413) {
					return failure(413, 'PayloadTooLarge', 'The upload is larger than this server accepts.');
				}
				console.error(`Proxy to the API failed: ${method} ${event.url.pathname}`, error);
				return timeout.signal.aborted
					? failure(504, 'GatewayTimeout', 'The server took too long to answer. Try again in a moment.')
					: failure(502, 'BadGateway', 'Could not reach the server. Try again in a moment.');
			} finally {
				clearTimeout(timer);
			}

			// Strip hop-by-hop and content-coding headers before re-emitting. fetch()
			// auto-decompresses the upstream body but leaves Content-Encoding/Content-Length
			// in place; re-streaming the now-plaintext body with those headers makes the
			// browser try to gunzip plaintext (ERR_CONTENT_DECODING_FAILED) and mismatches
			// length. We drop them and let the runtime recompute.
			const responseHeaders = new Headers(response.headers);
			responseHeaders.delete('content-encoding');
			responseHeaders.delete('content-length');
			responseHeaders.delete('transfer-encoding');
			responseHeaders.delete('connection');
			responseHeaders.delete('keep-alive');

			return new Response(response.body, {
				status: response.status,
				statusText: response.statusText,
				headers: responseHeaders
			});
		}

		const response = await resolve(event);
		for (const [name, value] of Object.entries(PAGE_SECURITY_HEADERS)) {
			response.headers.set(name, value);
		}
		return response;
	};
}
