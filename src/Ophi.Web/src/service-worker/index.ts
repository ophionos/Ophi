import { version } from '$app/env';
import { immutable, assets } from '$app/manifest';
import { asset, resolve } from '$app/paths';
import { self as sw } from '$app/service-worker';
import type { Path } from '$app/types';
import {
	API_CACHE,
	DATA_SOURCE_MESSAGE,
	PAGE_CACHE,
	cachedAt,
	endsSession,
	isFresh,
	isOfflineApi,
	precacheList,
	type DataSourceMessage
} from '#lib/offline/cache-policy.ts';
import { fetchAndSave, UpstreamDown } from '#lib/offline/network-first.ts';

const CACHE = `cache-${version}`;
const OFFLINE_PAGE = '/offline.html';
// $app/manifest paths are relative to the base path; resolve() and asset() make them absolute
// pathnames that the fetch handler can compare with url.pathname. Build output paths are plain
// strings, not app routes, hence the cast.
const ASSETS = precacheList(
	immutable.map((file) => resolve(file.path as Path)),
	assets.map((file) => asset(file.path)),
	OFFLINE_PAGE
);

sw.addEventListener('install', (event) => {
	event.waitUntil(
		caches
			.open(CACHE)
			.then((cache) => cache.addAll(ASSETS))
			.then(() => sw.skipWaiting())
	);
});

sw.addEventListener('activate', (event) => {
	event.waitUntil(
		caches.keys().then(async (keys) => {
			for (const key of keys) {
				// The account caches survive an app update; only old asset caches go.
				if (key !== CACHE && key !== PAGE_CACHE && key !== API_CACHE) await caches.delete(key);
			}
			sw.clients.claim();
		})
	);
});

/** Deletes every saved page and API read: they belong to the account that was signed in. */
function clearAccountData() {
	return Promise.all([caches.delete(PAGE_CACHE), caches.delete(API_CACHE)]);
}

async function notify(clientId: string, message: DataSourceMessage) {
	const client = clientId ? await sw.clients.get(clientId) : undefined;
	client?.postMessage(message);
}

/** A fresh saved copy of the request, or undefined. A stale copy is deleted. */
async function savedCopy(cacheName: string, request: Request): Promise<Response | undefined> {
	const cache = await caches.open(cacheName);
	const saved = await cache.match(request);
	if (!saved) return undefined;
	if (isFresh(saved, Date.now())) return saved;
	await cache.delete(request);
	return undefined;
}

/** Network first. A 200 is saved with a time stamp; a network failure falls back to a fresh copy. */
async function networkFirst(event: FetchEvent, cacheName: string): Promise<Response> {
	try {
		const response = await fetchAndSave(event.request, {
			fetch: (request) => fetch(request),
			open: () => caches.open(cacheName),
			clearAccountData,
			now: () => Date.now()
		});
		if (cacheName === API_CACHE) {
			void notify(event.clientId, { type: DATA_SOURCE_MESSAGE, offline: false });
		}
		return response;
	} catch (error) {
		const saved = await savedCopy(cacheName, event.request);
		if (cacheName === API_CACHE && saved) {
			void notify(event.clientId, {
				type: DATA_SOURCE_MESSAGE,
				offline: true,
				cachedAt: cachedAt(saved) ?? undefined
			});
		}
		if (saved) return saved;
		// No copy: the gateway's own answer says more than a failed fetch.
		if (error instanceof UpstreamDown) return error.response;
		if (event.request.mode === 'navigate') {
			const offline = await caches.match(OFFLINE_PAGE);
			if (offline) return offline;
		}
		throw error;
	}
}

sw.addEventListener('fetch', (event) => {
	const url = new URL(event.request.url);
	const origin = sw.location.origin;

	if (event.request.method !== 'GET') {
		// Login, logout, register and account deletion: the saved data may now be someone else's.
		if (endsSession(event.request.method, url, origin)) event.waitUntil(clearAccountData());
		return;
	}

	// Cache-first for static assets
	if (url.origin === origin && ASSETS.includes(url.pathname)) {
		event.respondWith(
			caches.match(event.request).then((cached) => cached || fetch(event.request))
		);
		return;
	}

	// The API reads the offline pages need; every other API call goes straight to the network.
	if (url.pathname.startsWith('/api')) {
		if (isOfflineApi(url, origin)) event.respondWith(networkFirst(event, API_CACHE));
		return;
	}

	// Pages: network first, with a saved copy for a reload while offline.
	if (event.request.mode === 'navigate' && url.origin === origin) {
		event.respondWith(networkFirst(event, PAGE_CACHE));
	}
});
