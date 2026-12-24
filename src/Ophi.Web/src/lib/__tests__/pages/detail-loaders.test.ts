import { describe, it, expect, vi, beforeEach } from 'vitest';
import { isHttpError } from '@sveltejs/kit';
import { api, ApiError } from '#lib/api/client.ts';
import { load as loadProduct } from '../../../routes/products/[id]/+page.ts';
import { load as loadBasket } from '../../../routes/baskets/[id]/+page.ts';
import { load as loadComparison } from '../../../routes/comparisons/[id]/+page.ts';

const notFound = () => Promise.reject(new ApiError('NotFound', 'Gone', undefined, 404));
const unavailable = () => Promise.reject(new ApiError('UnknownError', 'Down', undefined, 502));
const ok = () => Promise.resolve({ items: [] });

function client(overrides: Record<string, () => Promise<unknown>>) {
	const stub = new Proxy(overrides, { get: (target, name: string) => target[name] ?? ok });
	vi.spyOn(api, 'withFetch').mockReturnValue(stub as unknown as typeof api);
}

const event = {
	fetch: vi.fn(),
	params: { id: 'x' },
	parent: async () => ({ user: { id: 'u1' } })
} as never;

describe('detail page loaders', () => {
	beforeEach(() => {
		vi.restoreAllMocks();
	});

	it.each([
		['product', loadProduct, 'getProduct'],
		['basket', loadBasket, 'getBasket'],
		['comparison group', loadComparison, 'getComparisonGroup']
	])('should fail with a 404 page when the %s no longer exists', async (_name, load, method) => {
		client({ [method]: notFound });

		const error = await Promise.resolve(load(event)).catch((e) => e);

		expect(isHttpError(error, 404)).toBe(true);
	});

	it.each([
		['product', loadProduct, 'getProduct'],
		['basket', loadBasket, 'getBasket'],
		['comparison group', loadComparison, 'getComparisonGroup']
	])('should leave other %s errors alone', async (_name, load, method) => {
		client({ [method]: unavailable });

		const error = await Promise.resolve(load(event)).catch((e) => e);

		expect(error).toBeInstanceOf(ApiError);
	});

	it('should ask for the comparison settings without waiting for the group', async () => {
		const getSettings = vi.fn(() => Promise.resolve({ showLandedPrices: false }));
		client({ getComparisonGroup: () => new Promise(() => {}), getSettings });

		void loadComparison(event);

		await vi.waitFor(() => expect(getSettings).toHaveBeenCalled());
	});
});
