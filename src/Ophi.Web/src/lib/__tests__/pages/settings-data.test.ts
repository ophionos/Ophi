import { describe, it, expect, vi, beforeEach } from 'vitest';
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

beforeEach(() => vi.mocked(api.importProducts).mockReset());

describe('Settings data page — import preview', () => {
	it('should save nothing until the preview is confirmed', async () => {
		vi.mocked(api.importProducts).mockResolvedValue({ added: 2, skipped: 1, errors: ['Line 4: invalid URL'] });
		const { container } = render(DataPage);

		await chooseFile(container);

		expect(await screen.findByRole('status')).toHaveTextContent('2 added, 1 skipped (already tracked), 1 problem');
		expect(api.importProducts).toHaveBeenCalledExactlyOnceWith(expect.any(File), { preview: true });
		expect(screen.getByRole('list', { name: 'Import errors' })).toHaveTextContent('Line 4: invalid URL');

		await fireEvent.click(screen.getByRole('button', { name: 'Import' }));

		await waitFor(() => expect(screen.queryByRole('status')).not.toBeInTheDocument());
		expect(vi.mocked(api.importProducts).mock.calls[1]).toEqual([expect.any(File)]);
	});

	it('should offer no import when the file would add nothing', async () => {
		vi.mocked(api.importProducts).mockResolvedValue({ added: 0, skipped: 3, errors: [] });
		const { container } = render(DataPage);

		await chooseFile(container);
		await screen.findByRole('status');

		expect(screen.queryByRole('button', { name: 'Import' })).not.toBeInTheDocument();
		await fireEvent.click(screen.getByRole('button', { name: 'Close' }));
		expect(screen.queryByRole('status')).not.toBeInTheDocument();
	});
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
