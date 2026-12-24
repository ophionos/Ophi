import { describe, it, expect, vi, beforeEach } from 'vitest';
import { fx } from './fx.svelte';
import { api } from '#lib/api/client.ts';

vi.mock('#lib/api/client.ts', () => ({
	api: { getSettings: vi.fn(), getFxRates: vi.fn() }
}));

const rates = { base: 'EUR', asOf: '2026-09-24T00:00:00Z', rates: { EUR: 1, USD: 1.1367 }, supported: [] };

beforeEach(() => {
	vi.clearAllMocks();
	fx.reset();
	vi.mocked(api.getFxRates).mockResolvedValue(rates);
});

describe('fx store', () => {
	it('should not fetch rates when the user has no display currency', async () => {
		vi.mocked(api.getSettings).mockResolvedValue({ displayCurrency: null } as never);
		await fx.load();
		expect(api.getFxRates).not.toHaveBeenCalled();
		expect(fx.displayCurrency).toBeNull();
	});

	it('should fetch rates once when a display currency is set, sharing concurrent loads', async () => {
		vi.mocked(api.getSettings).mockResolvedValue({ displayCurrency: 'USD' } as never);
		await Promise.all([fx.load(), fx.load()]);
		await fx.load();
		expect(api.getSettings).toHaveBeenCalledTimes(1);
		expect(api.getFxRates).toHaveBeenCalledTimes(1);
		expect(fx.displayCurrency).toBe('USD');
		expect(fx.rates.USD).toBe(1.1367);
	});

	it('should leave conversion off when loading fails', async () => {
		vi.mocked(api.getSettings).mockRejectedValue(new Error('offline'));
		await fx.load();
		expect(fx.displayCurrency).toBeNull();
	});

	it('should retry on the next call when loading failed', async () => {
		vi.mocked(api.getSettings).mockRejectedValueOnce(new Error('offline'));
		vi.mocked(api.getSettings).mockResolvedValue({ displayCurrency: 'USD' } as never);
		await fx.load('a');

		await fx.load('a');

		expect(fx.displayCurrency).toBe('USD');
	});

	it('should load again, without the old preference, when the user changes', async () => {
		vi.mocked(api.getSettings).mockResolvedValueOnce({ displayCurrency: 'USD' } as never);
		vi.mocked(api.getSettings).mockResolvedValue({ displayCurrency: null } as never);
		await fx.load('a');

		await fx.load('b');

		expect(api.getSettings).toHaveBeenCalledTimes(2);
		expect(fx.displayCurrency).toBeNull();
		expect(fx.rates).toEqual({});
	});

	it('should ignore a load for the previous user that resolves late', async () => {
		let resolveFirst!: (value: unknown) => void;
		vi.mocked(api.getSettings).mockReturnValueOnce(new Promise((r) => (resolveFirst = r)) as never);
		vi.mocked(api.getSettings).mockResolvedValue({ displayCurrency: null } as never);
		const first = fx.load('a');
		await fx.load('b');

		resolveFirst({ displayCurrency: 'USD' });
		await first;

		expect(fx.displayCurrency).toBeNull();
	});

	it('should share the load when a caller does not know the user', async () => {
		vi.mocked(api.getSettings).mockResolvedValue({ displayCurrency: null } as never);
		await fx.load();
		await fx.load('a');
		await fx.load();

		expect(api.getSettings).toHaveBeenCalledTimes(1);
	});

	it('should fetch rates when a currency is chosen later', async () => {
		await fx.setDisplayCurrency('GBP');
		expect(api.getFxRates).toHaveBeenCalledTimes(1);
		expect(fx.displayCurrency).toBe('GBP');
	});
});
