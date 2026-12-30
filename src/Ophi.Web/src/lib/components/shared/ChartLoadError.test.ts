import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/svelte';
import PriceChart from '#lib/components/products/PriceChart.svelte';
import ComparisonChart from '#lib/components/comparisons/ComparisonChart.svelte';
import BasketHistoryChart from '#lib/components/baskets/BasketHistoryChart.svelte';
import { loadChart } from '#lib/utils/chart.ts';

vi.mock('#lib/utils/chart.ts', async () => ({
	...(await vi.importActual('#lib/utils/chart.ts')),
	loadChart: vi.fn()
}));

const history = [
	{ date: '2026-01-01', price: 10 },
	{ date: '2026-01-02', price: 9 }
];

function built() {
	return function MockChart() {
		return { destroy: vi.fn() };
	} as never;
}

describe('charts when Chart.js does not load', () => {
	beforeEach(() => {
		vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue({
			createLinearGradient: () => ({ addColorStop: vi.fn() })
		} as never);
		vi.mocked(loadChart).mockRejectedValueOnce(new TypeError('failed')).mockResolvedValue(built());
	});

	it.each([
		['price', () => render(PriceChart, { props: { history, currency: 'USD' } })],
		[
			'comparison',
			() =>
				render(ComparisonChart, {
					props: { products: [{ id: 'p', name: 'P', currency: 'USD', priceHistory: history }] as never }
				})
		],
		[
			'basket',
			() =>
				render(BasketHistoryChart, {
					props: { series: [{ host: 'shop.example', currency: 'USD', points: [] }] } as never
				})
		]
	])('should offer a retry that draws the %s chart', async (_name, draw) => {
		draw();

		await fireEvent.click(await screen.findByRole('button', { name: 'Retry' }));

		await waitFor(() => expect(screen.queryByText('Could not load the chart')).not.toBeInTheDocument());
		expect(screen.queryByText('Loading chart…')).not.toBeInTheDocument();
		expect(loadChart).toHaveBeenCalledTimes(2);
	});
});
