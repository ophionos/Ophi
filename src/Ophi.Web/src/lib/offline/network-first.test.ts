import { describe, it, expect, vi } from 'vitest';
import { fetchAndSave, UpstreamDown, type FetchAndSaveDeps } from './network-first';
import { CACHED_AT_HEADER } from './cache-policy';

const request = new Request('http://localhost/api/v1/products');

function deps(overrides: Partial<FetchAndSaveDeps> = {}) {
	const put = vi.fn<(request: Request, response: Response) => Promise<void>>().mockResolvedValue(undefined);
	return {
		put,
		fetch: vi.fn().mockResolvedValue(new Response('live', { status: 200 })),
		open: vi.fn().mockResolvedValue({ put }),
		clearAccountData: vi.fn().mockResolvedValue(undefined),
		now: () => 1000,
		...overrides
	};
}

describe('fetchAndSave', () => {
	it('should save a stamped copy of a 200 before answering', async () => {
		const d = deps();

		const response = await fetchAndSave(request, d);

		expect(await response.text()).toBe('live');
		const copy = d.put.mock.calls[0][1];
		expect(copy.headers.get(CACHED_AT_HEADER)).toBe('1000');
	});

	it('should return the live response when the cache is full', async () => {
		const d = deps();
		d.put.mockRejectedValue(new DOMException('full', 'QuotaExceededError'));

		const response = await fetchAndSave(request, d);

		expect(await response.text()).toBe('live');
	});

	it('should return the live response when the cache cannot be opened', async () => {
		const d = deps({ open: vi.fn().mockRejectedValue(new Error('no storage')) });

		const response = await fetchAndSave(request, d);

		expect(await response.text()).toBe('live');
	});

	it('should clear the account data and not save on a 401', async () => {
		const d = deps({ fetch: vi.fn().mockResolvedValue(new Response('no', { status: 401 })) });

		const response = await fetchAndSave(request, d);

		expect(response.status).toBe(401);
		expect(d.clearAccountData).toHaveBeenCalled();
		expect(d.put).not.toHaveBeenCalled();
	});

	it('should reject when the network fails', async () => {
		const d = deps({ fetch: vi.fn().mockRejectedValue(new TypeError('offline')) });

		await expect(fetchAndSave(request, d)).rejects.toThrow('offline');
	});

	it.each([502, 503, 504])('should treat a %i as a network failure that keeps the answer', async (status) => {
		const d = deps({ fetch: vi.fn().mockResolvedValue(new Response('down', { status })) });

		const failure = await fetchAndSave(request, d).catch((error: unknown) => error);

		expect(failure).toBeInstanceOf(UpstreamDown);
		expect((failure as UpstreamDown).response.status).toBe(status);
		expect(d.put).not.toHaveBeenCalled();
	});

	it('should pass a 500 on as an answer', async () => {
		const d = deps({ fetch: vi.fn().mockResolvedValue(new Response('bug', { status: 500 })) });

		expect((await fetchAndSave(request, d)).status).toBe(500);
	});
});
