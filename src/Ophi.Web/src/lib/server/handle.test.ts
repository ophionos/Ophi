import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import type { RequestEvent } from '@sveltejs/kit';

import { createHandle } from './handle';

const handle = createHandle('http://api:5000');

type HandleInput = Parameters<typeof handle>[0];

function makeEvent(
	path: string,
	init: RequestInit = {},
	getClientAddress: () => string = () => '203.0.113.7'
): RequestEvent {
	const url = new URL(`http://localhost:3000${path}`);
	return {
		url,
		request: new Request(url, init),
		getClientAddress
	} as unknown as RequestEvent;
}

async function runHandle(
	event: RequestEvent,
	resolve = vi.fn(async () => new Response('<html></html>'))
) {
	return handle({ event, resolve } as unknown as HandleInput);
}

describe('createHandle', () => {
	let fetchMock: ReturnType<typeof vi.fn>;

	beforeEach(() => {
		fetchMock = vi.fn(async () => new Response('{}', { status: 200 }));
		vi.stubGlobal('fetch', fetchMock);
	});

	afterEach(() => {
		vi.unstubAllGlobals();
	});

	function forwardedHeaders(): Headers {
		const init = fetchMock.mock.calls[0][1] as RequestInit;
		return init.headers as Headers;
	}

	it('should set X-Forwarded-For to the client address when proxying to the API', async () => {
		await runHandle(makeEvent('/api/v1/auth/login', { method: 'POST', body: '{}' }));

		expect(fetchMock).toHaveBeenCalledWith('http://api:5000/api/v1/auth/login', expect.anything());
		expect(forwardedHeaders().get('x-forwarded-for')).toBe('203.0.113.7');
	});

	it('should overwrite a client-supplied X-Forwarded-For when proxying to the API', async () => {
		await runHandle(
			makeEvent('/api/v1/auth/login', {
				method: 'POST',
				body: '{}',
				headers: { 'X-Forwarded-For': '1.2.3.4, 5.6.7.8' }
			})
		);

		expect(forwardedHeaders().get('x-forwarded-for')).toBe('203.0.113.7');
	});

	it('should drop other client-supplied forwarding headers when proxying to the API', async () => {
		await runHandle(
			makeEvent('/api/v1/products', {
				headers: {
					'X-Forwarded-Proto': 'https',
					'X-Forwarded-Host': 'evil.example',
					'X-Real-IP': '1.2.3.4',
					Forwarded: 'for=1.2.3.4'
				}
			})
		);

		const headers = forwardedHeaders();
		expect(headers.get('x-forwarded-proto')).toBeNull();
		expect(headers.get('x-forwarded-host')).toBeNull();
		expect(headers.get('x-real-ip')).toBeNull();
		expect(headers.get('forwarded')).toBeNull();
	});

	it('should proxy without X-Forwarded-For when the client address is unavailable', async () => {
		await runHandle(
			makeEvent('/api/v1/products', { headers: { 'X-Forwarded-For': '1.2.3.4' } }, () => {
				throw new Error('Could not determine clientAddress');
			})
		);

		expect(fetchMock).toHaveBeenCalledOnce();
		expect(forwardedHeaders().get('x-forwarded-for')).toBeNull();
	});

	it('should drop connection headers when proxying a request', async () => {
		const event = makeEvent('/api/v1/products');
		// Set after construction: a browser-like Request refuses some of these names.
		const headers = new Headers({
			Connection: 'keep-alive',
			'Keep-Alive': 'timeout=5',
			Expect: '100-continue',
			Upgrade: 'h2c',
			'Transfer-Encoding': 'chunked',
			Accept: 'application/json'
		});
		Object.defineProperty(event, 'request', { value: { method: 'GET', headers } });

		await runHandle(event);

		const sent = forwardedHeaders();
		for (const name of ['connection', 'keep-alive', 'expect', 'upgrade', 'transfer-encoding']) {
			expect(sent.get(name)).toBeNull();
		}
		expect(sent.get('accept')).toBe('application/json');
	});

	it('should set security headers when serving a page', async () => {
		const response = await runHandle(makeEvent('/dashboard'));

		expect(response.headers.get('x-frame-options')).toBe('DENY');
		expect(response.headers.get('x-content-type-options')).toBe('nosniff');
		expect(response.headers.get('referrer-policy')).toBe('strict-origin-when-cross-origin');
		expect(fetchMock).not.toHaveBeenCalled();
	});

	it('should leave the content security policy SvelteKit set when serving a page', async () => {
		const resolve = vi.fn(
			async () => new Response('<html></html>', { headers: { 'Content-Security-Policy': "default-src 'self'" } })
		);

		const response = await runHandle(makeEvent('/dashboard'), resolve);

		expect(response.headers.get('content-security-policy')).toBe("default-src 'self'");
	});

	it('should ask the API for an uncompressed answer when proxying', async () => {
		await runHandle(makeEvent('/api/v1/products', { headers: { 'Accept-Encoding': 'gzip, br' } }));

		expect(forwardedHeaders().get('accept-encoding')).toBe('identity');
	});

	describe('request body', () => {
		function streamingEvent(source: ReadableStream<Uint8Array>) {
			return makeEvent('/api/v1/account/backup', {
				method: 'POST',
				body: source,
				duplex: 'half'
			} as RequestInit);
		}

		function sentBody(): ReadableStream<Uint8Array> {
			return (fetchMock.mock.calls[0][1] as RequestInit).body as ReadableStream<Uint8Array>;
		}

		it('should call the API before the body has ended', async () => {
			let controller!: ReadableStreamDefaultController<Uint8Array>;
			const source = new ReadableStream<Uint8Array>({ start: (c) => void (controller = c) });

			await runHandle(streamingEvent(source));

			expect(fetchMock).toHaveBeenCalledOnce();
			expect((fetchMock.mock.calls[0][1] as { duplex?: string }).duplex).toBe('half');
			controller.enqueue(new Uint8Array([1, 2]));
			controller.close();
			expect([...new Uint8Array(await new Response(sentBody()).arrayBuffer())]).toEqual([1, 2]);
		});

		it('should send no body for a GET', async () => {
			await runHandle(makeEvent('/api/v1/products'));

			expect((fetchMock.mock.calls[0][1] as RequestInit).body).toBeUndefined();
		});

		it('should drain the upload instead of cancelling it when the API stops reading', async () => {
			// adapter-node destroys the client's socket on cancel, and the answer goes with it.
			const cancel = vi.fn();
			let pulls = 0;
			const source = new ReadableStream<Uint8Array>({
				pull: (c) => (++pulls > 3 ? c.close() : c.enqueue(new Uint8Array(1))),
				cancel
			});
			fetchMock.mockImplementation(async (_url: string, init: RequestInit) => {
				await (init.body as ReadableStream).cancel();
				return new Response('{"error":"TooLarge"}', { status: 413 });
			});

			const response = await runHandle(streamingEvent(source));

			expect(response.status).toBe(413);
			await vi.waitFor(() => expect(pulls).toBeGreaterThan(3));
			expect(cancel).not.toHaveBeenCalled();
		});

		it('should answer 413 when the body is over the adapter limit', async () => {
			const source = new ReadableStream<Uint8Array>({
				pull: (c) => c.error(Object.assign(new Error('Payload Too Large'), { status: 413 }))
			});
			fetchMock.mockImplementation(async (_url: string, init: RequestInit) => {
				await new Response(init.body).arrayBuffer();
				return new Response('{}');
			});

			const response = await runHandle(streamingEvent(source));

			expect(response.status).toBe(413);
			expect(await response.json()).toMatchObject({ error: 'PayloadTooLarge' });
		});
	});

	describe('upstream failures', () => {
		beforeEach(() => {
			vi.spyOn(console, 'error').mockImplementation(() => {});
		});

		afterEach(() => {
			vi.useRealTimers();
			vi.restoreAllMocks();
		});

		/** A fetch that never answers; it only ends when aborted. */
		function hangingFetch() {
			fetchMock.mockImplementation(
				(_url: string, init: RequestInit) =>
					new Promise((_resolve, reject) =>
						init.signal!.addEventListener('abort', () => reject(init.signal!.reason))
					)
			);
		}

		it('should answer 502 with an error body when the API refuses the connection', async () => {
			fetchMock.mockRejectedValue(new TypeError('fetch failed'));

			const response = await runHandle(makeEvent('/api/v1/products'));

			expect(response.status).toBe(502);
			expect(await response.json()).toEqual({ error: 'BadGateway', message: expect.any(String) });
		});

		it.each([
			['/api/v1/products', 30_000],
			['/api/v1/account/backup', 300_000],
			['/api/v1/products/import', 300_000],
			['/api/v1/stores/import', 300_000],
			['/api/v1/stores/detect', 300_000],
			['/api/v1/stores/test', 300_000],
			['/api/v1/products/p1/urls/u1/challenge', 300_000]
		])('should answer 504 for %s after %i ms without response headers', async (path, limit) => {
			vi.useFakeTimers();
			hangingFetch();
			let status: number | undefined;
			const done = runHandle(makeEvent(path, { method: 'POST' })).then((r) => (status = r.status));

			await vi.advanceTimersByTimeAsync(limit - 1);
			expect(status).toBeUndefined();
			await vi.advanceTimersByTimeAsync(1);
			await done;

			expect(status).toBe(504);
		});

		it('should not abort a response whose headers arrived in time', async () => {
			vi.useFakeTimers();
			await runHandle(makeEvent('/api/v1/events'));

			await vi.advanceTimersByTimeAsync(600_000);

			expect((fetchMock.mock.calls[0][1] as RequestInit).signal!.aborted).toBe(false);
		});
	});
});
