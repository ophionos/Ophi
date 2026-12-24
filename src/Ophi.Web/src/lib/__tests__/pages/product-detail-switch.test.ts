import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/svelte';
import ProductDetailPage from '../../../routes/products/[id]/+page.svelte';
import { api, ApiError, type PriceHistory, type ProductDetail } from '#lib/api/client.ts';
import { page } from '../../../test/reactivePage.svelte.ts';
import type { PageData } from '../../../routes/products/[id]/$types';

vi.mock('$app/state', async () => await import('../../../test/reactivePage.svelte.ts'));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));

// The chart is a canvas; this stub shows which series the page handed it.
vi.mock('#lib/components/products/PriceChart.svelte', async () => ({
	default: (await import('../../../test/PriceChartStub.svelte')).default
}));

function product(id: string, name: string): ProductDetail {
	return {
		id,
		name,
		url: `https://shop.example/${id}`,
		currentPrice: 100,
		currency: 'USD',
		status: 'active',
		isFavourite: false,
		isOutOfStock: false,
		storeCount: 1,
		alertCount: 0,
		tags: [],
		customFields: [],
		urls: [],
		hasCurrencyMismatch: false,
		statistics: { min: 90, max: 110, average: 100, current: 100 },
		alerts: []
	};
}

function history(label: string): PriceHistory {
	return {
		productId: label,
		history: [
			{ date: '2026-01-01', price: 1, label },
			{ date: '2026-01-02', price: 2, label }
		]
	} as unknown as PriceHistory;
}

function data(id: string, name: string): PageData {
	return {
		product: product(id, name),
		priceHistory: history(`${id}-7`),
		comparisonGroups: [],
		tags: [],
		stores: [],
		challengeAvailable: false
	} as unknown as PageData;
}

function deferred<T>() {
	let resolve!: (value: T) => void;
	const promise = new Promise<T>((r) => (resolve = r));
	return { promise, resolve };
}

const series = () => screen.getByTestId('chart-series').textContent;
const range = (name: string) => screen.getByRole('button', { name });

describe('Product detail page: stale responses', () => {
	beforeEach(() => {
		vi.restoreAllMocks();
		page.params = { id: 'a' };
		vi.spyOn(api, 'getScrapeLog').mockResolvedValue({ items: [] });
	});

	it('should keep the last chosen range when an earlier range answers late', async () => {
		const year = deferred<PriceHistory>();
		vi.spyOn(api, 'getPriceHistory').mockImplementation((_id, days) =>
			days === 365 ? year.promise : Promise.resolve(history(`a-${days}`))
		);
		render(ProductDetailPage, { props: { data: data('a', 'Alpha') } });

		await fireEvent.click(range('1y'));
		await fireEvent.click(range('7d'));
		year.resolve(history('a-365'));
		await year.promise;
		await new Promise((r) => setTimeout(r));

		expect(series()).toBe('a-7');
	});

	it('should ignore a refresh of the previous product', async () => {
		const slow = deferred<ProductDetail>();
		vi.spyOn(api, 'getPriceHistory').mockResolvedValue(history('a-7'));
		vi.spyOn(api, 'getProduct').mockReturnValue(slow.promise);
		const { rerender } = render(ProductDetailPage, { props: { data: data('a', 'Alpha') } });
		// The live refresh is the path under test: with no price yet it polls while SSE is down.
		vi.useFakeTimers();
		await rerender({
			data: {
				...data('a', 'Alpha'),
				product: {
					...product('a', 'Alpha'),
					currentPrice: undefined,
					status: 'pending',
					urls: [
						{
							id: 'u',
							url: 'https://shop.example/a',
							currency: 'USD',
							failureCount: 0,
							status: 'pending',
							isOutOfStock: false
						}
					]
				}
			} as unknown as PageData
		});
		await vi.advanceTimersByTimeAsync(3000);
		expect(api.getProduct).toHaveBeenCalledWith('a');
		vi.useRealTimers();

		page.params = { id: 'b' };
		await rerender({ data: data('b', 'Bravo') });
		slow.resolve(product('a', 'Alpha'));
		await new Promise((r) => setTimeout(r));

		expect(screen.getByRole('heading', { level: 1 })).toHaveTextContent('Bravo');
	});

	it.each([
		['the refetch after an edit', 'getProduct'],
		['the save itself', 'updateProduct']
	] as const)('should keep the new product on screen when %s ends after the switch', async (_name, slowCall) => {
		const slow = deferred<ProductDetail>();
		vi.spyOn(api, 'getPriceHistory').mockResolvedValue(history('a-7'));
		vi.spyOn(api, 'updateProduct').mockResolvedValue(product('a', 'Alpha') as never);
		vi.spyOn(api, 'getProduct').mockResolvedValue(product('a', 'Alpha'));
		vi.spyOn(api, slowCall).mockReturnValue(slow.promise as never);
		const { rerender } = render(ProductDetailPage, { props: { data: data('a', 'Alpha') } });
		await fireEvent.click(screen.getByRole('button', { name: /^edit/i }));
		const dialog = await screen.findByRole('dialog');
		await fireEvent.input(within(dialog).getByLabelText(/name/i), { target: { value: 'Alpha 2' } });
		await fireEvent.click(within(dialog).getByRole('button', { name: /save/i }));
		await waitFor(() => expect(api[slowCall]).toHaveBeenCalled());

		page.params = { id: 'b' };
		await rerender({ data: data('b', 'Bravo') });
		slow.resolve(product('a', 'Alpha'));
		await new Promise((r) => setTimeout(r));

		expect(screen.getByRole('heading', { level: 1 })).toHaveTextContent('Bravo');
		expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
	});

	it('should not add the previous product\'s new alert to this one', async () => {
		const slow = deferred<unknown>();
		vi.spyOn(api, 'createAlert').mockReturnValue(slow.promise as never);
		const { rerender } = render(ProductDetailPage, { props: { data: data('a', 'Alpha') } });
		await fireEvent.click(screen.getByRole('button', { name: 'Create Alert' }));
		const dialog = await screen.findByRole('dialog');
		await fireEvent.click(within(dialog).getByRole('button', { name: /create alert/i }));
		await waitFor(() => expect(api.createAlert).toHaveBeenCalled());

		page.params = { id: 'b' };
		await rerender({ data: data('b', 'Bravo') });
		slow.resolve({ id: 'x', targetPrice: 12.34, condition: 'below', active: true, currency: 'USD', hasCurrencyMismatch: false });
		await new Promise((r) => setTimeout(r));

		expect(document.body.textContent).not.toContain('12.34');
	});

	it('should go back to the 7 day range on another product', async () => {
		vi.spyOn(api, 'getPriceHistory').mockImplementation((id, days) => Promise.resolve(history(`${id}-${days}`)));
		const { rerender } = render(ProductDetailPage, { props: { data: data('a', 'Alpha') } });
		await fireEvent.click(range('30d'));

		page.params = { id: 'b' };
		await rerender({ data: data('b', 'Bravo') });

		expect(range('7d').className).toContain('bg-brand');
		expect(range('30d').className).not.toContain('bg-brand ');
		expect(series()).toBe('b-7');
	});

	it('should not show the previous product\'s scrape history', async () => {
		vi.spyOn(api, 'getScrapeLog').mockResolvedValue({
			items: [
				{
					id: 'e1',
					success: false,
					error: 'Alpha timed out',
					durationMs: 1,
					isOutOfStock: false,
					createdAt: '2026-01-01T00:00:00Z'
				}
			]
		} as never);
		const { rerender } = render(ProductDetailPage, { props: { data: data('a', 'Alpha') } });
		await fireEvent.click(screen.getByRole('button', { name: /scrape history/i }));
		expect(await screen.findByText('Alpha timed out')).toBeInTheDocument();

		page.params = { id: 'b' };
		await rerender({ data: data('b', 'Bravo') });

		expect(screen.queryByText('Alpha timed out')).not.toBeInTheDocument();
	});

	it('should show the server\'s field error in the alert form, once', async () => {
		vi.spyOn(api, 'createAlert').mockRejectedValue(
			new ApiError('ValidationError', 'Check the form', { TargetPrice: ['Target is too high'] }, 400)
		);
		const { toast } = await import('#lib/stores/toast.svelte.ts');
		const toastError = vi.spyOn(toast, 'error');
		render(ProductDetailPage, { props: { data: data('a', 'Alpha') } });
		await fireEvent.click(screen.getByRole('button', { name: 'Create Alert' }));
		const dialog = await screen.findByRole('dialog');

		await fireEvent.click(within(dialog).getByRole('button', { name: /create alert/i }));

		await waitFor(() => expect(within(dialog).getByText('Target is too high')).toBeInTheDocument());
		expect(toastError).not.toHaveBeenCalled();
	});
});
