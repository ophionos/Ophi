import { describe, it, expect, vi, beforeEach } from 'vitest';
import { onMount } from 'svelte';
import { render, screen, waitFor, fireEvent } from '@testing-library/svelte';
import StoresPage from '../../../routes/stores/+page.svelte';
import { page } from '$app/state';
import { afterNavigate, replaceState } from '$app/navigation';
import { api, ApiError } from '#lib/api/client.ts';
import { toast } from '#lib/stores/toast.svelte.ts';
import type { Store } from '#lib/api/client.ts';
import type { PageData } from '../../../routes/stores/$types';

// The page imports the api client; none of its methods are called during mount, but the
// module must exist and not throw at import time.
vi.mock('#lib/api/client.ts', async () => {
	const actual = await vi.importActual('#lib/api/client.ts');
	return {
		...actual,
		api: {
			updateSettings: vi.fn(),
			testDiscordWebhook: vi.fn(),
			getWebhookTargets: vi.fn(),
			listApiKeys: vi.fn(),
			getStores: vi.fn(),
			updateStore: vi.fn(),
			createStore: vi.fn(),
			importStore: vi.fn(),
			deleteStore: vi.fn()
		}
	};
});

const amazonStore: Store = {
	id: 'store-1',
	storeId: 'amazon',
	name: 'Amazon',
	domainPatterns: ['amazon.com'],
	selectors: {
		priceSelectors: ['.a-price'],
		nameSelectors: ['#title'],
		imageSelectors: ['#img']
	},
	isBuiltIn: true,
	priceLocale: 'en-US',
	requiresJavaScript: false
};

// A user-defined (editable) store — auto-open is only valid for these.
const customStore: Store = {
	id: 'store-2',
	storeId: 'mystore',
	name: 'My Store',
	domainPatterns: ['mystore.com'],
	selectors: {
		priceSelectors: ['.price'],
		nameSelectors: ['.name'],
		imageSelectors: ['.img']
	},
	isBuiltIn: false,
	priceLocale: 'en-US',
	requiresJavaScript: false
};

function renderStores(
	editParam?: string,
	storeList: Store[] = [customStore],
	shippingRates: unknown[] = []
) {
	page.url = new URL(
		editParam
			? `http://localhost/stores?edit=${encodeURIComponent(editParam)}`
			: 'http://localhost/stores'
	) as unknown as typeof page.url;

	return render(StoresPage, {
		props: {
			data: {
				user: { id: '1', email: 'a@b.com', name: 'A' },
				stores: storeList,
				shippingRates
			} as unknown as PageData
		}
	});
}

describe('Store Configurations Page', () => {
	beforeEach(() => {
		vi.clearAllMocks();
		page.url = new URL('http://localhost/stores') as unknown as typeof page.url;
		// SvelteKit runs afterNavigate on mount too.
		vi.mocked(afterNavigate).mockImplementation((callback) => {
			onMount(() => callback({ type: 'enter', shallow: false, to: { url: page.url } } as never));
		});
	});

	it('should show the store counts only on the filter chips', () => {
		renderStores();
		expect(screen.getByTestId('store-filter-all')).toHaveTextContent('All (1)');
		expect(screen.getByTestId('store-filter-custom')).toHaveTextContent('Custom (1)');
		expect(screen.queryByTestId('stat-total-stores')).not.toBeInTheDocument();
	});

	it('should list the shipping costs when the user has set some', () => {
		renderStores(undefined, [customStore], [
			{ host: 'amazon.es', amount: 3, currency: 'EUR', freeAbove: 50 }
		]);
		expect(screen.getByTestId('shipping-rates-section')).toHaveTextContent('amazon.es');
		expect(screen.getByTestId('shipping-rates-section')).toHaveTextContent('free above €50.00');
	});

	it('should show the empty state with an add action when no stores exist', () => {
		renderStores(undefined, []);
		expect(screen.getByText('No stores configured')).toBeInTheDocument();
		expect(screen.getByRole('button', { name: 'Add your first store' })).toBeInTheDocument();
	});

	it('should auto-open the edit modal when arrived at via ?edit=<domain>', async () => {
		// A passing render here is itself the regression guard: the old code looped forever
		// (effect_update_depth_exceeded) when ?edit matched a store.
		renderStores('www.mystore.com');

		await waitFor(() => {
			expect(screen.getByText('Edit Store Configuration')).toBeInTheDocument();
		});
	});

	it('should not call replaceState while mounting', async () => {
		// On a direct load, onMount runs before SvelteKit's router has started, and the dev build
		// throws "Cannot call replaceState(...) before router is initialized" (#63).
		renderStores('www.mystore.com');

		await waitFor(() => expect(screen.getByText('Edit Store Configuration')).toBeInTheDocument());
		expect(replaceState).not.toHaveBeenCalled();
	});

	it('should strip the ?edit param when the auto-opened modal closes', async () => {
		renderStores('www.mystore.com');

		await waitFor(() => expect(screen.getByText('Edit Store Configuration')).toBeInTheDocument());
		await fireEvent.click(screen.getByRole('button', { name: 'Close' }));

		await waitFor(() =>
			expect(screen.queryByText('Edit Store Configuration')).not.toBeInTheDocument()
		);
		expect(replaceState).toHaveBeenCalledTimes(1);
		const urlArg = vi.mocked(replaceState).mock.calls[0][0] as URL;
		expect(new URL(urlArg, 'http://localhost').searchParams.has('edit')).toBe(false);
	});

	it('should stay closed after the modal is dismissed', async () => {
		renderStores('www.mystore.com');

		await waitFor(() => expect(screen.getByText('Edit Store Configuration')).toBeInTheDocument());

		await fireEvent.click(screen.getByRole('button', { name: 'Close' }));

		await waitFor(() =>
			expect(screen.queryByText('Edit Store Configuration')).not.toBeInTheDocument()
		);
	});

	it('should not open the edit modal for a built-in store', async () => {
		// Built-in stores are not editable, so a ?edit deep-link to one is a no-op.
		renderStores('www.amazon.com', [amazonStore]);

		await Promise.resolve();
		expect(screen.queryByText('Edit Store Configuration')).not.toBeInTheDocument();
		expect(replaceState).not.toHaveBeenCalled();
	});

	it('should not open the edit modal without an ?edit param', async () => {
		renderStores();

		// Give effects/onMount a tick to run.
		await Promise.resolve();
		expect(screen.queryByText('Edit Store Configuration')).not.toBeInTheDocument();
		expect(replaceState).not.toHaveBeenCalled();
	});

	it('should open the editor when ?edit arrives while already on the page', async () => {
		renderStores();
		const callback = vi.mocked(afterNavigate).mock.calls.at(-1)![0];

		callback({
			type: 'goto',
			shallow: false,
			to: { url: new URL('http://localhost/stores?edit=mystore.com') }
		} as never);

		expect(await screen.findByText('Edit Store Configuration')).toBeInTheDocument();
	});

	it('should show an import failure inline and allow another try', async () => {
		vi.mocked(api.importStore).mockRejectedValue(new Error('Store already exists'));
		const toastError = vi.spyOn(toast, 'error');
		renderStores();
		await fireEvent.click(screen.getByRole('button', { name: 'Import' }));
		await fireEvent.input(screen.getByPlaceholderText(/storeId/), {
			target: {
				value: '{"storeId":"x","name":"X","domainPatterns":["x.com"],"selectors":{}}'
			}
		});
		const buttons = screen.getAllByRole('button', { name: 'Import' });
		await fireEvent.click(buttons.at(-1)!);

		expect(await screen.findByRole('alert')).toHaveTextContent('Store already exists');
		expect(screen.queryByText('Importing...')).not.toBeInTheDocument();
		expect(toastError).not.toHaveBeenCalled();
	});

	it('should show field errors in the form when saving fails', async () => {
		vi.mocked(api.updateStore).mockRejectedValue(
			new ApiError('Validation', 'Validation failed', { name: ['Name is taken'] })
		);
		const toastError = vi.spyOn(toast, 'error');
		renderStores('mystore.com');
		await screen.findByText('Edit Store Configuration');

		await fireEvent.submit(screen.getByRole('dialog').querySelector('form')!);

		expect(await screen.findByText('Name is taken')).toBeInTheDocument();
		expect(toastError).not.toHaveBeenCalled();
	});
});
