import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/svelte';
import ProductEditModal from '#lib/components/products/ProductEditModal.svelte';
import type { Product, Tag } from '#lib/api/client.ts';

const tag = { id: 't1', name: 'Sale', color: '#3b82f6', weight: 0, productCount: 0 } as Tag;

const product = {
	id: 'p1',
	name: 'Headphones',
	currency: 'USD',
	status: 'active',
	tags: [],
	customFields: []
} as unknown as Product;

function renderModal(availableTags: Tag[]) {
	const onClose = vi.fn();
	render(ProductEditModal, {
		props: {
			isOpen: true,
			product,
			onClose,
			onSave: vi.fn(),
			availableTags,
			productTags: [],
			onAddTag: vi.fn(),
			onRemoveTag: vi.fn()
		} as never
	});
	return onClose;
}

describe('Escape in a modal with a tag picker', () => {
	it.each([
		['with tags to add', [tag]],
		['with no tags to add', []]
	])('should close only the dropdown %s', async (_, availableTags) => {
		const onClose = renderModal(availableTags);
		const addButton = screen.getByTestId('add-tag-button');
		await fireEvent.click(addButton);

		await fireEvent.keyDown(addButton, { key: 'Escape' });

		expect(screen.queryByTestId('tag-dropdown')).not.toBeInTheDocument();
		expect(onClose).not.toHaveBeenCalled();

		await fireEvent.keyDown(addButton, { key: 'Escape' });
		expect(onClose).toHaveBeenCalledOnce();
	});

	it('should close only the dropdown when an option has focus', async () => {
		const onClose = renderModal([tag]);
		await fireEvent.click(screen.getByTestId('add-tag-button'));
		const option = screen.getByRole('option', { name: 'Sale' });
		option.focus();

		await fireEvent.keyDown(option, { key: 'Escape' });

		expect(screen.queryByTestId('tag-dropdown')).not.toBeInTheDocument();
		expect(screen.getByTestId('add-tag-button')).toHaveFocus();
		expect(onClose).not.toHaveBeenCalled();
	});
});
