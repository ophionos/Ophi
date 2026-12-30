// @vitest-environment node
import { describe, it, expect, vi } from 'vitest';
import { render } from 'svelte/server';
import ComparisonsPage from '../../../routes/comparisons/+page.svelte';
import DashboardPage from '../../../routes/dashboard/+page.svelte';
import ProductPage from '../../../routes/products/[id]/+page.svelte';
import StoresPage from '../../../routes/stores/+page.svelte';
import TagsPage from '../../../routes/tags/+page.svelte';

// The server HTML is what a user sees until hydration finishes. A list that only fills from an
// $effect renders its empty state here, then jumps to the real rows.
vi.mock('$app/navigation', () => ({ goto: vi.fn(), afterNavigate: vi.fn(), replaceState: vi.fn() }));
vi.mock('$app/env', () => ({ browser: false }));
vi.mock('$app/state', () => ({ page: { url: new URL('http://localhost/dashboard'), params: {}, shallow: null } }));

const base = { user: null, authChecked: true, isPublic: false };

describe('List and detail pages — server render', () => {
	it('should render the comparison groups from the page data, not the empty state', () => {
		const { body } = render(ComparisonsPage, {
			props: { data: { ...base, groups: [{ id: 'g1', name: 'Laptops', productCount: 3 }] } as never }
		});

		expect(body).toContain('Laptops');
		expect(body).not.toContain('No comparison groups yet');
	});

	it('should render the tags from the page data, not the empty state', () => {
		const { body } = render(TagsPage, {
			props: {
				data: { ...base, tags: [{ id: 't1', name: 'Gaming', color: '#3366ff', productCount: 2 }] } as never
			}
		});

		expect(body).toContain('Gaming');
		expect(body).not.toContain('No tags yet');
	});

	it('should render the watchlist from the page data, not the empty state', () => {
		const product = {
			id: 'p1', name: 'Headphones', url: 'https://shop.example/p1', currentPrice: 99, currency: 'USD', status: 'active',
			isFavourite: false, isOutOfStock: false, storeCount: 1, alertCount: 0, tags: [], customFields: []
		};
		const empty = {
			items: [], total: 0, page: 1, pageSize: 24, atLowestCount: 0, priceDropCount: 0, withAlertsCount: 0,
			needsActionCount: 0, nearTargetCount: 0, productCount: 0, urlCount: 0, stores: []
		};
		const { body } = render(DashboardPage, {
			props: {
				data: {
					...base,
					products: { ...empty, items: [product], total: 1, productCount: 1, urlCount: 1 },
					tags: [], actionProducts: empty, challengeAvailable: false
				} as never
			}
		});

		expect(body).toContain('Headphones');
		expect(body).toContain('1 product · 1 URL');
		expect(body).not.toContain('Start tracking prices');
	});

	it('should render the stores from the page data, not the empty state', () => {
		const store = {
			id: 's1', storeId: 'shop', name: 'Corner Shop', domainPatterns: ['shop.example'], isBuiltIn: false,
			selectors: { priceSelectors: [], nameSelectors: [], imageSelectors: [] },
			priceLocale: 'en-US', requiresJavaScript: false
		};
		const { body } = render(StoresPage, {
			props: { data: { ...base, stores: [store], shippingRates: [] } as never }
		});

		expect(body).toContain('Corner Shop');
		expect(body).not.toContain('No stores configured');
	});

	it('should render the product from the page data', () => {
		const product = {
			id: 'p1', name: 'Headphones', url: 'https://shop.example/p1', currentPrice: 99, currency: 'USD',
			status: 'active', isFavourite: false, isOutOfStock: false, hasPriceAnomaly: false, urls: [],
			alerts: [], tags: [], customFields: [], createdAt: '2026-01-01T00:00:00Z',
			statistics: { min: 99, max: 99, average: 99 }
		};
		const { body } = render(ProductPage, {
			props: {
				data: {
					...base, product, priceHistory: { history: [] }, comparisonGroups: [], tags: [],
					stores: [], challengeAvailable: false, showLandedPrices: false, shippingRates: []
				} as never
			}
		});

		expect(body).toContain('Headphones');
		expect(body).toContain('Danger Zone');
	});
});
