import { liveUpdates, type LiveUpdateEvent } from '#lib/stores/liveUpdates.svelte.ts';

const MIN_GAP_MS = 5000;

/** A refetch limited for pushes. Make it once per component and `cancel` it on destroy. */
export interface Coalesced {
	(): void;
	/** The refetch itself, without the limit. */
	run: () => void | Promise<void>;
	cancel: () => void;
}

/**
 * Runs `run` at once, then at most every 5 s, with one more run after a burst: a busy account gets
 * many pushes a second. A hidden tab runs nothing and catches up once when it is visible.
 */
export function coalesce(run: () => void | Promise<void>): Coalesced {
	let last = -Infinity;
	let timer: ReturnType<typeof setTimeout> | null = null;
	let awaitingVisible = false;

	function onVisibility() {
		if (document.hidden) return;
		stopWaiting();
		request();
	}

	function stopWaiting() {
		if (!awaitingVisible) return;
		awaitingVisible = false;
		document.removeEventListener('visibilitychange', onVisibility);
	}

	function fire() {
		timer = null;
		if (document.hidden) return request();
		last = Date.now();
		void run();
	}

	function request() {
		if (document.hidden) {
			if (awaitingVisible) return;
			awaitingVisible = true;
			document.addEventListener('visibilitychange', onVisibility);
			return;
		}
		if (timer) return;
		const wait = last + MIN_GAP_MS - Date.now();
		if (wait > 0) timer = setTimeout(fire, wait);
		else fire();
	}

	return Object.assign(request, {
		run,
		cancel() {
			if (timer) clearTimeout(timer);
			timer = null;
			stopWaiting();
		}
	});
}

export interface LiveRefreshOptions {
	/** Which pushed SSE events should trigger a refresh. */
	matches: (evt: LiveUpdateEvent) => boolean;
	/** The refetch: coalesced on a push or reconnect, run as is on a fallback poll tick. */
	refresh: Coalesced;
	/** Poll only while this is true (and SSE is down). Default: always. */
	shouldPoll?: () => boolean;
	/** Fallback poll cadence. Default 3000ms. */
	intervalMs?: number;
	/** Optional cap on fallback polls so a dead target can't poll forever. */
	maxPolls?: number;
}

/**
 * The standard "live surface" wiring in one place: refresh on matching SSE pushes, and fall back
 * to polling only while the SSE connection is down. It also refreshes once when the stream comes
 * back after a drop, since pushes sent during the gap are lost. Call from inside a `$effect` and return its
 * result as the cleanup — reads of `liveUpdates.connected` and `shouldPoll()` happen during the
 * effect run, so the effect re-wires itself when either changes:
 *
 * ```ts
 * const reload = coalesce(refresh);
 * onDestroy(reload.cancel);
 * $effect(() => liveRefresh({ matches: (e) => e.type === 'scrape-completed', refresh: reload }));
 * ```
 */
export function liveRefresh(opts: LiveRefreshOptions): () => void {
	const unsubscribe = liveUpdates.subscribe(
		(evt) => {
			if (opts.matches(evt)) opts.refresh();
		},
		() => opts.refresh()
	);

	let interval: ReturnType<typeof setInterval> | undefined;
	if (!liveUpdates.connected && (opts.shouldPoll?.() ?? true)) {
		let polls = 0;
		interval = setInterval(() => {
			if (document.hidden) return;
			polls += 1;
			if (opts.maxPolls !== undefined && polls > opts.maxPolls) {
				clearInterval(interval);
				return;
			}
			opts.refresh.run();
		}, opts.intervalMs ?? 3000);
	}

	return () => {
		unsubscribe();
		if (interval) clearInterval(interval);
	};
}
