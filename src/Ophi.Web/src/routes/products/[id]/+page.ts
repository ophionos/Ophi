import type { PageLoad } from './$types';
import { api } from '#lib/api/client.ts';
import { rethrowNotFound } from '#lib/utils/notFound.ts';

export const load: PageLoad = async ({ fetch, parent, params }) => {
	const { user } = await parent();
	if (!user) {
		return {
			product: null,
			priceHistory: null,
			comparisonGroups: [],
			tags: [],
			stores: [],
			challengeAvailable: false,
			showLandedPrices: false,
			shippingRates: []
		};
	}

	const client = api.withFetch(fetch);
	const [product, priceHistory, groups, tagsResult, storesResult, challenge, settings, ratesResult] = await Promise.all([
		client.getProduct(params.id).catch(rethrowNotFound('Product')),
		client.getPriceHistory(params.id, 7).catch(rethrowNotFound('Product')),
		client.getComparisonGroups(),
		client.getTags(),
		client.getStores(),
		// Optional feature: a failure only hides the "Solve challenge" button.
		client.getChallengeAvailability().catch(() => ({ available: false })),
		// Optional: a failure only leaves landed prices off and the rate list empty.
		client.getSettings().catch(() => null),
		client.listShippingRates().catch(() => ({ items: [] }))
	]);

	return {
		product,
		priceHistory,
		comparisonGroups: groups.items,
		tags: tagsResult.items,
		// Used to hide the "Store configuration" gear on built-in store URLs (those stores
		// aren't editable). Matched by domain so it works before a product's first scrape.
		stores: storesResult.items,
		challengeAvailable: challenge.available,
		showLandedPrices: settings?.showLandedPrices ?? false,
		shippingRates: ratesResult.items
	};
};
