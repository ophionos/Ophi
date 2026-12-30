import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/svelte';
import AlertRow from './AlertRow.svelte';

vi.mock('$app/paths', () => ({
	resolve: (path: string) => `/base/${path}`
}));

const baseAlert = {
	id: 'a1',
	targetPrice: 80,
	condition: 'below' as const,
	active: true,
	currency: 'USD',
	hasCurrencyMismatch: false
};

function renderRow(overrides: Record<string, unknown> = {}) {
	const props = {
		alert: baseAlert,
		productCurrency: 'USD',
		onDelete: vi.fn().mockResolvedValue(undefined),
		onRedenominate: vi.fn().mockResolvedValue(undefined),
		...overrides
	};
	render(AlertRow, { props });
	return props;
}

describe('AlertRow', () => {
	it('should show the condition and the target formatted in the alert currency', () => {
		renderRow();
		expect(screen.getByText(/Below:/)).toHaveTextContent('$80.00');
	});

	it('should show a percentage target for percentDrop alerts', () => {
		renderRow({ alert: { ...baseAlert, condition: 'percentDrop', targetPrice: 15 } });
		expect(screen.getByText(/Drop %:/)).toHaveTextContent('15%');
	});

	it('should show the last-triggered date when the alert has fired', () => {
		renderRow({ alert: { ...baseAlert, lastTriggered: '2026-09-01T10:00:00Z' } });
		expect(screen.getByText(/Last triggered/)).toBeInTheDocument();
	});

	it('should not link to the product when no product is given', () => {
		renderRow();
		expect(screen.queryByRole('link')).not.toBeInTheDocument();
	});

	it('should link to the product when a product is given', () => {
		renderRow({ product: { id: 'p1', name: 'Sony WH-1000XM5' } });
		const link = screen.getByRole('link', { name: 'Sony WH-1000XM5' });
		expect(link).toHaveAttribute('href', '/base/products/p1');
	});

	it('should ask for confirmation before deleting', async () => {
		const { onDelete } = renderRow();

		await fireEvent.click(screen.getByLabelText('Delete alert'));

		expect(screen.getByRole('dialog')).toHaveTextContent(/cannot be undone/);
		expect(onDelete).not.toHaveBeenCalled();
	});

	it('should not delete when the confirmation is cancelled', async () => {
		const { onDelete } = renderRow();

		await fireEvent.click(screen.getByLabelText('Delete alert'));
		await fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));

		expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
		expect(onDelete).not.toHaveBeenCalled();
	});

	it('should call onDelete once confirmed and disable the button while it is in flight', async () => {
		let finish!: () => void;
		const onDelete = vi.fn(() => new Promise<void>((r) => (finish = r)));
		renderRow({ onDelete });

		const button = screen.getByLabelText('Delete alert');
		await fireEvent.click(button);
		await fireEvent.click(screen.getByRole('button', { name: 'Delete' }));
		expect(onDelete).toHaveBeenCalledOnce();
		expect(button).toBeDisabled();

		finish();
		await waitFor(() => expect(button).not.toBeDisabled());
		expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
	});

	it('should give the row actions a tooltip and a visible label', () => {
		renderRow({ onToggleActive: vi.fn().mockResolvedValue(undefined) });

		const del = screen.getByLabelText('Delete alert');
		expect(del).toHaveAttribute('title', 'Delete alert');
		expect(del).toHaveTextContent('Delete');
		expect(screen.getByLabelText('Pause alert')).toHaveTextContent('Pause');
	});

	describe('distance to the target', () => {
		it('should show the current price and how far it is above a below-target', () => {
			renderRow({ productCurrentPrice: 129 });
			expect(screen.getByTestId('alert-distance')).toHaveTextContent('$129.00 now · $49.00 above target');
		});

		it('should not claim the target is reached when the alert counts only stores in stock', () => {
			renderRow({ productCurrentPrice: 79.5, alert: { ...baseAlert, inStockOnly: true } });
			expect(screen.getByTestId('alert-distance')).toHaveTextContent('fires only while in stock');
			expect(screen.getByTestId('alert-row')).toHaveTextContent('in stock only');
		});

		it('should say the target is reached when the price is at or below a below-target', () => {
			renderRow({ productCurrentPrice: 79.5 });
			expect(screen.getByTestId('alert-distance')).toHaveTextContent('$79.50 now · target reached');
		});

		it('should show how far the price is below an above-target', () => {
			renderRow({ alert: { ...baseAlert, condition: 'above', targetPrice: 150 }, productCurrentPrice: 120 });
			expect(screen.getByTestId('alert-distance')).toHaveTextContent('$120.00 now · $30.00 below target');
		});

		it('should show how far a percentDrop alert is below its reference price', () => {
			renderRow({
				alert: { ...baseAlert, condition: 'percentDrop', targetPrice: 15, referencePrice: 100 },
				productCurrentPrice: 90
			});
			expect(screen.getByTestId('alert-distance')).toHaveTextContent('$90.00 now · 10% below $100.00');
		});

		it.each([null, 90])('should show only the current price when a percentDrop alert has reference %s', (referencePrice) => {
			renderRow({
				alert: { ...baseAlert, condition: 'percentDrop', targetPrice: 15, referencePrice },
				productCurrentPrice: 90
			});
			expect(screen.getByTestId('alert-distance')).toHaveTextContent(/^\$90\.00 now$/);
		});

		it('should not show a distance when the product has no current price', () => {
			renderRow();
			expect(screen.queryByTestId('alert-distance')).not.toBeInTheDocument();
		});

		it('should not show a distance when the alert is dormant', () => {
			renderRow({
				alert: { ...baseAlert, hasCurrencyMismatch: true },
				productCurrency: 'EUR',
				productCurrentPrice: 100
			});
			expect(screen.queryByTestId('alert-distance')).not.toBeInTheDocument();
		});
	});

	describe('thumbnail', () => {
		it('should show the product image when the row names its product', () => {
			renderRow({ product: { id: 'p1', name: 'Widget' }, productImageUrl: 'https://img.example/w.png' });
			expect(screen.getByRole('img', { name: 'Widget' })).toHaveAttribute('src', 'https://img.example/w.png');
		});

		it('should show the product initial when there is no image', () => {
			renderRow({ product: { id: 'p1', name: 'widget' } });
			expect(screen.getByTestId('alert-thumbnail')).toHaveTextContent('W');
		});

		it('should not show a thumbnail when the row does not name its product', () => {
			renderRow({ productImageUrl: 'https://img.example/w.png' });
			expect(screen.queryByTestId('alert-thumbnail')).not.toBeInTheDocument();
		});
	});

	describe('pause toggle', () => {
		it('should not render a pause control when onToggleActive is not given', () => {
			renderRow();
			expect(screen.queryByLabelText('Pause alert')).not.toBeInTheDocument();
		});

		it('should offer Pause for an active alert and call onToggleActive', async () => {
			const onToggleActive = vi.fn().mockResolvedValue(undefined);
			renderRow({ onToggleActive });
			await fireEvent.click(screen.getByLabelText('Pause alert'));
			expect(onToggleActive).toHaveBeenCalledOnce();
		});

		it('should offer Resume and say Paused for a paused alert', () => {
			renderRow({ alert: { ...baseAlert, active: false }, onToggleActive: vi.fn() });
			expect(screen.getByLabelText('Resume alert')).toBeInTheDocument();
			expect(screen.getByText(/Paused/)).toBeInTheDocument();
		});
	});

	describe('state icon', () => {
		it('should show the active bell in the brand colour', () => {
			renderRow();
			expect(screen.getByTestId('alert-state-icon')).toHaveClass('bg-brand-light');
		});

		it('should show a paused alert in gray', () => {
			renderRow({ alert: { ...baseAlert, active: false } });
			expect(screen.getByTestId('alert-state-icon')).not.toHaveClass('bg-brand-light');
		});
	});

	describe('selection', () => {
		it('should render a labelled checkbox when onSelectChange is given', async () => {
			const onSelectChange = vi.fn();
			renderRow({ product: { id: 'p1', name: 'Widget' }, selected: false, onSelectChange });
			const box = screen.getByRole('checkbox', { name: 'Select alert for Widget' });
			await fireEvent.click(box);
			expect(onSelectChange).toHaveBeenCalledWith(true);
		});
	});

	describe('dormant alert', () => {
		const dormant = { ...baseAlert, currency: 'USD', hasCurrencyMismatch: true };

		it('should explain the dormancy with both currencies', () => {
			renderRow({ alert: dormant, productCurrency: 'EUR' });
			expect(screen.getByTestId('alert-currency-mismatch')).toHaveTextContent(
				/target is in USD, product is now priced in\s+EUR/
			);
		});

		it('should use the warning token for the dormancy explanation', () => {
			renderRow({ alert: dormant, productCurrency: 'EUR' });
			expect(screen.getByTestId('alert-currency-mismatch')).toHaveClass('text-warning');
		});

		it('should open the redenominate form and close it after a successful submit', async () => {
			const onRedenominate = vi.fn().mockResolvedValue(undefined);
			renderRow({ alert: dormant, productCurrency: 'EUR', productCurrentPrice: 100, onRedenominate });

			await fireEvent.click(screen.getByTestId('redenominate-alert'));
			const form = screen.getByTestId('redenominate-form');
			await fireEvent.submit(form);

			expect(onRedenominate).toHaveBeenCalledWith(90);
			await waitFor(() => expect(screen.queryByTestId('redenominate-form')).not.toBeInTheDocument());
		});

		it('should keep the form open when the redenominate call fails', async () => {
			const onRedenominate = vi.fn().mockRejectedValue(new Error('Currency changed'));
			renderRow({ alert: dormant, productCurrency: 'EUR', productCurrentPrice: 100, onRedenominate });

			await fireEvent.click(screen.getByTestId('redenominate-alert'));
			await fireEvent.submit(screen.getByTestId('redenominate-form'));

			await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('Currency changed'));
			expect(screen.getByTestId('redenominate-form')).toBeInTheDocument();
		});
	});
});
