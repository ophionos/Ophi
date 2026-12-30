import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/svelte';
import BackupCard from './BackupCard.svelte';
import { api } from '#lib/api/client.ts';
import { downloadBlob } from '#lib/utils/download.ts';

vi.mock('#lib/api/client.ts', async () => {
	const actual = await vi.importActual('#lib/api/client.ts');
	return { ...actual, api: { exportBackup: vi.fn(), importBackup: vi.fn() } };
});
vi.mock('#lib/utils/download.ts', () => ({ downloadBlob: vi.fn() }));

const result = {
	settingsRestored: true,
	shippingRatesRestored: 3,
	basketsRestored: 2,
	basketAlertsAdded: 2,
	tagsAdded: 2,
	comparisonGroupsAdded: 1,
	storesAdded: 0,
	storesKept: 1,
	productsAdded: 5,
	productsSkipped: 2,
	pricePointsAdded: 300,
	alertsAdded: 3,
	alertsPaused: 1,
	warnings: ['1 alert(s) were imported paused: the account reached its limit of 100 active alerts.']
};

beforeEach(() => vi.clearAllMocks());

describe('BackupCard', () => {
	it('should download the backup under the server-provided file name', async () => {
		vi.mocked(api.exportBackup).mockResolvedValue(
			new Response('{}', {
				headers: { 'Content-Disposition': 'attachment; filename=ophi-backup-2026-09-25.json' }
			})
		);
		render(BackupCard);
		await fireEvent.click(screen.getByRole('button', { name: /Download backup/ }));
		await waitFor(() => expect(downloadBlob).toHaveBeenCalledOnce());
		// Response.blob() returns Node's native Blob, not jsdom's global — so no expect.any(Blob).
		const [blob, name] = vi.mocked(downloadBlob).mock.calls[0];
		expect(name).toBe('ophi-backup-2026-09-25.json');
		expect(await blob.text()).toBe('{}');
	});

	it('should restore a file and summarise what was added, skipped and paused', async () => {
		vi.mocked(api.importBackup).mockResolvedValue(result);
		render(BackupCard);
		const file = new File(['{}'], 'ophi-backup.json', { type: 'application/json' });
		await fireEvent.change(screen.getByLabelText('Restore from a backup file'), {
			target: { files: [file] }
		});

		expect(await screen.findByRole('status')).toHaveTextContent('Nothing is saved yet');
		expect(api.importBackup).toHaveBeenCalledExactlyOnceWith(file, { preview: true });
		await fireEvent.click(screen.getByRole('button', { name: 'Restore' }));
		await waitFor(() => expect(screen.getByRole('status')).not.toHaveTextContent('Nothing is saved yet'));
		expect(vi.mocked(api.importBackup).mock.calls[1]).toEqual([file]);
		const summary = screen.getByRole('status');
		expect(summary).toHaveTextContent('5 products added');
		expect(summary).toHaveTextContent('2 already tracked');
		expect(summary).toHaveTextContent('imported paused');
		expect(summary).toHaveTextContent('3 shipping rates');
		expect(summary).toHaveTextContent('2 baskets restored');
		expect(summary).toHaveTextContent('2 basket alerts added');
	});

	it('should not mention baskets when none were restored', async () => {
		vi.mocked(api.importBackup).mockResolvedValue({ ...result, basketsRestored: 0, basketAlertsAdded: 0 });
		render(BackupCard);
		await fireEvent.change(screen.getByLabelText('Restore from a backup file'), {
			target: { files: [new File(['{}'], 'ophi-backup.json')] }
		});

		expect(await screen.findByRole('status')).not.toHaveTextContent('basket');
	});

	it('should drop the preview when cancelled', async () => {
		vi.mocked(api.importBackup).mockResolvedValue(result);
		render(BackupCard);
		await fireEvent.change(screen.getByLabelText('Restore from a backup file'), {
			target: { files: [new File(['{}'], 'ophi-backup.json')] }
		});
		await screen.findByRole('status');

		await fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));

		expect(screen.queryByRole('status')).not.toBeInTheDocument();
		expect(api.importBackup).toHaveBeenCalledOnce();
	});

	it('should announce a failed restore', async () => {
		vi.mocked(api.importBackup).mockRejectedValue(new Error('Not an Ophi backup this server can read'));
		render(BackupCard);
		await fireEvent.change(screen.getByLabelText('Restore from a backup file'), {
			target: { files: [new File(['x'], 'bad.json')] }
		});
		expect(await screen.findByRole('alert')).toHaveTextContent('Not an Ophi backup');
	});
});
