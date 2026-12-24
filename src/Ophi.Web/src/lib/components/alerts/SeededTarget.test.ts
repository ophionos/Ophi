import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/svelte';
import AlertForm from './AlertForm.svelte';
import RedenominateAlertForm from './RedenominateAlertForm.svelte';
import AlertModal from './AlertModal.svelte';

const alertProps = {
	productName: 'Headphones',
	currentPrice: 1200,
	currency: 'USD',
	onSubmit: vi.fn(),
	onCancel: vi.fn()
};

const redenominateProps = {
	oldCurrency: 'GBP',
	currency: 'USD',
	currentPrice: 1200,
	onSubmit: vi.fn(),
	onCancel: vi.fn()
};

const type = (value: string) =>
	fireEvent.input(screen.getByRole('spinbutton'), { target: { value } });

describe('AlertForm target', () => {
	it('should keep the typed target when the product refreshes', async () => {
		const { rerender } = render(AlertForm, { props: alertProps });
		await type('999');

		await rerender({ ...alertProps, currentPrice: 1100 });

		expect(screen.getByRole('spinbutton')).toHaveValue(999);
	});

	it('should seed 10 for a percentage drop and the money default for the others', async () => {
		render(AlertForm, { props: alertProps });
		expect(screen.getByRole('spinbutton')).toHaveValue(1080);

		await fireEvent.click(screen.getByRole('radio', { name: /by percentage/ }));
		expect(screen.getByRole('spinbutton')).toHaveValue(10);

		await fireEvent.click(screen.getByRole('radio', { name: /goes above/ }));
		expect(screen.getByRole('spinbutton')).toHaveValue(1080);
	});

	it('should not overwrite an edited target when the condition changes', async () => {
		render(AlertForm, { props: alertProps });
		await type('25');

		await fireEvent.click(screen.getByRole('radio', { name: /by percentage/ }));

		expect(screen.getByRole('spinbutton')).toHaveValue(25);
	});

	it('should seed again from the current price when the modal is reopened', async () => {
		const props = {
			isOpen: true,
			productName: 'Headphones',
			currentPrice: 1200,
			currency: 'USD',
			onClose: vi.fn(),
			onSave: vi.fn()
		};
		const { rerender } = render(AlertModal, { props });
		await type('999');

		await rerender({ ...props, isOpen: false });
		await rerender({ ...props, currentPrice: 1000 });

		expect(screen.getByRole('spinbutton')).toHaveValue(900);
	});
});

describe('RedenominateAlertForm target', () => {
	it('should keep the typed target when the product refreshes', async () => {
		const { rerender } = render(RedenominateAlertForm, { props: redenominateProps });
		await type('999');

		await rerender({ ...redenominateProps, currentPrice: 1100 });

		expect(screen.getByRole('spinbutton')).toHaveValue(999);
	});
});
