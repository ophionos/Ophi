import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/svelte';
import DataPage from '../../../routes/settings/data/+page.svelte';
import { api } from '#lib/api/client.ts';

vi.mock('#lib/api/client.ts', async () => {
	const actual = await vi.importActual('#lib/api/client.ts');
	return { ...actual, api: { importProducts: vi.fn(), exportProducts: vi.fn() } };
});

const chooseFile = (container: HTMLElement) =>
	fireEvent.change(container.querySelector('input[accept=".csv"]')!, {
		target: { files: [new File(['url'], 'products.csv')] }
	});

describe('Settings data page — import errors', () => {
	it('should list the reason for each row that failed and clear it on the next import', async () => {
		const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
		vi.mocked(api.importProducts).mockResolvedValueOnce({
			added: 1,
			skipped: 0,
			errors: ['Line 2: invalid URL', 'Line 3: price is not a number']
		});
		const { container } = render(DataPage);

		await chooseFile(container);

		const list = await screen.findByRole('list', { name: 'Import errors' });
		expect(within(list).getAllByRole('listitem').map((i) => i.textContent)).toEqual([
			'Line 2: invalid URL',
			'Line 3: price is not a number'
		]);
		expect(warn).not.toHaveBeenCalled();

		vi.mocked(api.importProducts).mockResolvedValueOnce({ added: 1, skipped: 0, errors: [] });
		await chooseFile(container);

		await waitFor(() =>
			expect(screen.queryByRole('list', { name: 'Import errors' })).not.toBeInTheDocument()
		);
	});
});
