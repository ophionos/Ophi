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

import { liveRefresh } from './liveRefresh';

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
			refresh
		});

		emit({ type: 'scrape-completed' });
		emit({ type: 'notification' });

		expect(refresh).toHaveBeenCalledTimes(1);
		cleanup();
	});

	it('should refresh once when the stream reopens after a drop', () => {
		const refresh = vi.fn();
		const cleanup = liveRefresh({ matches: () => false, refresh, shouldPoll: () => false });

		for (const l of reconnectListeners) l();

		expect(refresh).toHaveBeenCalledTimes(1);
		cleanup();
		expect(reconnectListeners.size).toBe(0);
	});

	it('should poll while disconnected', () => {
		const refresh = vi.fn();
		const cleanup = liveRefresh({
			matches: () => false,
			refresh,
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
			refresh,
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
			refresh,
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
			refresh,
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
			refresh,
			intervalMs: 1000
		});

		cleanup();
		emit({ type: 'scrape-completed' });
		vi.advanceTimersByTime(5000);

		expect(refresh).not.toHaveBeenCalled();
	});

	it('should coalesce a burst of scrape pushes into a leading and one trailing refresh', () => {
		connected = true;
		const refresh = vi.fn();
		const cleanup = liveRefresh({ matches: () => true, refresh });

		for (let i = 0; i < 20; i++) emit({ type: 'scrape-completed' });
		expect(refresh).toHaveBeenCalledTimes(1);

		vi.advanceTimersByTime(4999);
		expect(refresh).toHaveBeenCalledTimes(1);
		vi.advanceTimersByTime(1);
		expect(refresh).toHaveBeenCalledTimes(2);

		vi.advanceTimersByTime(20000);
		expect(refresh).toHaveBeenCalledTimes(2);
		cleanup();
	});

	it('should allow at most one refresh per 5 s while scrape pushes keep coming', () => {
		connected = true;
		const refresh = vi.fn();
		const cleanup = liveRefresh({ matches: () => true, refresh });

		for (let second = 0; second < 15; second++) {
			emit({ type: 'scrape-completed' });
			vi.advanceTimersByTime(1000);
		}

		// At 0 s, then at 5, 10 and 15 s.
		expect(refresh).toHaveBeenCalledTimes(4);
		cleanup();
	});

	it('should refresh on every notification push, even during a scrape burst', () => {
		connected = true;
		const refresh = vi.fn();
		const cleanup = liveRefresh({ matches: () => true, refresh });

		emit({ type: 'scrape-completed' });
		emit({ type: 'notification' });
		emit({ type: 'notification' });

		expect(refresh).toHaveBeenCalledTimes(3);
		cleanup();
	});

	it('should drop the pending trailing refresh on cleanup', () => {
		connected = true;
		const refresh = vi.fn();
		const cleanup = liveRefresh({ matches: () => true, refresh });

		emit({ type: 'scrape-completed' });
		emit({ type: 'scrape-completed' });
		cleanup();
		vi.advanceTimersByTime(10000);

		expect(refresh).toHaveBeenCalledTimes(1);
	});
});
