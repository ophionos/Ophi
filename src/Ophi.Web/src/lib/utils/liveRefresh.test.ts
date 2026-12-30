import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import type { LiveUpdateEvent } from '#lib/stores/liveUpdates.svelte.ts';

// Controllable fake of the SSE store: tests flip `connected` and emit events directly.
const listeners = new Set<(evt: LiveUpdateEvent) => void>();
const reconnectListeners = new Set<() => void>();
let connected = false;

vi.mock('#lib/stores/liveUpdates.svelte.ts', () => ({
	liveUpdates: {
		get connected() {
			return connected;
		},
		subscribe(listener: (evt: LiveUpdateEvent) => void, onReconnect?: () => void) {
			listeners.add(listener);
			if (onReconnect) reconnectListeners.add(onReconnect);
			return () => {
				listeners.delete(listener);
				if (onReconnect) reconnectListeners.delete(onReconnect);
			};
		}
	}
}));

function emit(evt: LiveUpdateEvent) {
	for (const l of listeners) l(evt);
}

import { liveRefresh, coalesce } from './liveRefresh';

describe('liveRefresh', () => {
	beforeEach(() => {
		listeners.clear();
		reconnectListeners.clear();
		connected = false;
		vi.useFakeTimers();
	});

	afterEach(() => {
		vi.useRealTimers();
	});

	it('should refresh when a matching event is pushed', () => {
		const refresh = vi.fn();
		const cleanup = liveRefresh({
			matches: (evt) => evt.type === 'scrape-completed',
			refresh: coalesce(refresh)
		});

		emit({ type: 'scrape-completed' });
		emit({ type: 'notification' });

		expect(refresh).toHaveBeenCalledTimes(1);
		cleanup();
	});

	it('should refresh once when the stream reopens after a drop', () => {
		const refresh = vi.fn();
		const cleanup = liveRefresh({ matches: () => false, refresh: coalesce(refresh), shouldPoll: () => false });

		for (const l of reconnectListeners) l();

		expect(refresh).toHaveBeenCalledTimes(1);
		cleanup();
		expect(reconnectListeners.size).toBe(0);
	});

	it('should poll while disconnected', () => {
		const refresh = vi.fn();
		const cleanup = liveRefresh({
			matches: () => false,
			refresh: coalesce(refresh),
			intervalMs: 1000
		});

		vi.advanceTimersByTime(3000);

		expect(refresh).toHaveBeenCalledTimes(3);
		cleanup();
	});

	it('should not poll while connected', () => {
		connected = true;
		const refresh = vi.fn();
		const cleanup = liveRefresh({
			matches: () => false,
			refresh: coalesce(refresh),
			intervalMs: 1000
		});

		vi.advanceTimersByTime(5000);

		expect(refresh).not.toHaveBeenCalled();
		cleanup();
	});

	it('should not poll when shouldPoll returns false', () => {
		const refresh = vi.fn();
		const cleanup = liveRefresh({
			matches: () => false,
			refresh: coalesce(refresh),
			shouldPoll: () => false,
			intervalMs: 1000
		});

		vi.advanceTimersByTime(5000);

		expect(refresh).not.toHaveBeenCalled();
		cleanup();
	});

	it('should stop polling after maxPolls', () => {
		const refresh = vi.fn();
		const cleanup = liveRefresh({
			matches: () => false,
			refresh: coalesce(refresh),
			intervalMs: 1000,
			maxPolls: 2
		});

		vi.advanceTimersByTime(10000);

		expect(refresh).toHaveBeenCalledTimes(2);
		cleanup();
	});

	it('should unsubscribe and stop polling on cleanup', () => {
		const refresh = vi.fn();
		const cleanup = liveRefresh({
			matches: () => true,
			refresh: coalesce(refresh),
			intervalMs: 1000
		});

		cleanup();
		emit({ type: 'scrape-completed' });
		vi.advanceTimersByTime(5000);

		expect(refresh).not.toHaveBeenCalled();
	});

	describe('coalescing', () => {
		let hidden = false;

		beforeEach(() => {
			hidden = false;
			vi.spyOn(document, 'hidden', 'get').mockImplementation(() => hidden);
			connected = true;
		});

		afterEach(() => vi.restoreAllMocks());

		function setHidden(value: boolean) {
			hidden = value;
			document.dispatchEvent(new Event('visibilitychange'));
		}

		it('should refresh at most twice when 50 events arrive in 5 s', () => {
			const refresh = vi.fn();
			const cleanup = liveRefresh({ matches: () => true, refresh: coalesce(refresh) });

			for (let i = 0; i < 50; i++) {
				emit({ type: 'scrape-completed' });
				vi.advanceTimersByTime(100);
			}

			expect(refresh.mock.calls.length).toBeLessThanOrEqual(2);
			vi.advanceTimersByTime(60_000);
			expect(refresh).toHaveBeenCalledTimes(2);
			cleanup();
		});

		it('should refresh at once again when 5 s have passed', () => {
			const refresh = vi.fn();
			const reload = coalesce(refresh);

			reload();
			vi.advanceTimersByTime(5000);
			reload();

			expect(refresh).toHaveBeenCalledTimes(2);
		});

		it('should keep the trailing refresh when the wiring is redone', () => {
			const refresh = vi.fn();
			const reload = coalesce(refresh);
			const first = liveRefresh({ matches: () => true, refresh: reload });
			emit({ type: 'scrape-completed' });
			emit({ type: 'scrape-completed' });
			first();
			const second = liveRefresh({ matches: () => true, refresh: reload });

			vi.advanceTimersByTime(5000);

			expect(refresh).toHaveBeenCalledTimes(2);
			second();
		});

		it('should skip while the tab is hidden and catch up once when it is visible', () => {
			const refresh = vi.fn();
			const cleanup = liveRefresh({ matches: () => true, refresh: coalesce(refresh) });

			setHidden(true);
			emit({ type: 'scrape-completed' });
			emit({ type: 'scrape-completed' });
			vi.advanceTimersByTime(60_000);
			expect(refresh).not.toHaveBeenCalled();

			setHidden(false);
			vi.advanceTimersByTime(60_000);

			expect(refresh).toHaveBeenCalledTimes(1);
			cleanup();
		});

		it('should not poll while the tab is hidden', () => {
			connected = false;
			hidden = true;
			const refresh = vi.fn();
			const cleanup = liveRefresh({
				matches: () => false,
				refresh: coalesce(refresh),
				intervalMs: 1000,
				maxPolls: 2
			});

			vi.advanceTimersByTime(10_000);
			expect(refresh).not.toHaveBeenCalled();
			setHidden(false);
			vi.advanceTimersByTime(10_000);

			expect(refresh).toHaveBeenCalledTimes(2);
			cleanup();
		});

		it('should drop a pending refresh when cancelled', () => {
			const refresh = vi.fn();
			const reload = coalesce(refresh);
			reload();
			reload();

			reload.cancel();
			vi.advanceTimersByTime(60_000);

			expect(refresh).toHaveBeenCalledTimes(1);
		});
	});
});
