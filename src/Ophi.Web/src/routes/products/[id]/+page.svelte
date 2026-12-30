<script lang="ts">
	import type { PageData } from './$types';
	import { onDestroy } from 'svelte';
	import { goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { page } from '$app/state';
	import {
		api,
		type ProductDetail,
		type PriceHistory,
		type ComparisonGroup,
		type AlertCondition,
		type ProductUrl,
		type ShippingRate
	} from '#lib/api/client.ts';
	import { tags } from '#lib/stores/tags.svelte.ts';
	import PriceChart from '#lib/components/products/PriceChart.svelte';
	import AlertModal from '#lib/components/alerts/AlertModal.svelte';
	import AlertList from '#lib/components/alerts/AlertList.svelte';
	import ProductEditModal from '#lib/components/products/ProductEditModal.svelte';
	import ProductHero from '#lib/components/products/ProductHero.svelte';
	import PriceStats from '#lib/components/products/PriceStats.svelte';
	import AddToBasketModal from '#lib/components/baskets/AddToBasketModal.svelte';
	import ComparisonGroupPanel from '#lib/components/products/ComparisonGroupPanel.svelte';
	import ConfirmModal from '#lib/components/shared/ConfirmModal.svelte';
	import ProductUrlCard from '#lib/components/products/ProductUrlCard.svelte';
	import ShippingRateModal from '#lib/components/shipping/ShippingRateModal.svelte';
	import AddUrlModal from '#lib/components/products/AddUrlModal.svelte';
	import ChallengeModal from '#lib/components/products/ChallengeModal.svelte';
	import ScrapeHistory from '#lib/components/products/ScrapeHistory.svelte';
	import { toast } from '#lib/stores/toast.svelte.ts';
	import {
		ExternalLink,
		Bell,
		BellPlus,
		Pencil,
		Link,
		Plus,
		ChevronRight,
		TrendingUp as TrendIcon,
		PackageX,
		TriangleAlert,
		ListTree,
		Scale,
		ShoppingBasket
	} from 'lucide-svelte';
	import { fly } from 'svelte/transition';
	import { isBuiltInStoreUrl } from '#lib/utils/storeMatch.ts';
	import { isAwaitingScrape } from '#lib/utils/awaitingScrape.ts';
	import { bestPriceUrlId as findBestPriceUrlId } from '#lib/utils/bestPrice.ts';
	import { findShippingRate, shippingHost } from '#lib/utils/shipping.ts';
	import { coalesce, liveRefresh } from '#lib/utils/liveRefresh.ts';
	import SectionCard from '#lib/components/shared/SectionCard.svelte';
	import { formatStatus } from '#lib/format.ts';

	let { data: pageData }: { data: PageData } = $props();

	let productId = $derived(page.params.id ?? '');
	// Writable deriveds, so the server render has the product. Not deep state: replace, never mutate.
	let product = $derived<ProductDetail | null>(pageData.product);
	let priceHistory = $derived<PriceHistory | null>(pageData.priceHistory);
	let comparisonGroups = $derived<ComparisonGroup[]>(pageData.comparisonGroups);
	let addToBasketOpen = $state(false);

	// An effect on purpose: the tag store is module state, which server requests would share.
	$effect(() => {
		tags.set(pageData.tags);
	});

	// Shipping: the rate list and the setting come from the loader; saving a rate refetches the
	// product because landed prices are computed server-side.
	let shippingRates = $derived<ShippingRate[]>([...(pageData.shippingRates ?? [])]);
	let shippingUrl = $state<ProductUrl | null>(null);
	const showLandedPrices = $derived(pageData.showLandedPrices ?? false);
	const shippingRate = $derived(shippingUrl ? (findShippingRate(shippingRates, shippingUrl.url) ?? null) : null);

	async function handleShippingSaved(saved: ShippingRate) {
		shippingRates = [...shippingRates.filter((r) => r.host !== saved.host), saved];
		shippingUrl = null;
		toast.success(`Shipping cost for ${saved.host} saved`);
		await refreshProduct();
	}

	let historyDays = $state(7);
	let historyLoading = $state(false);
	// Bumped on a range or product change, so a late history answer for the old one is dropped.
	let historyRequest = 0;
	let showAlertModal = $state(false);
	let showEditModal = $state(false);
	let showDeleteConfirm = $state(false);
	let showAddUrlModal = $state(false);
	let challengeUrlId = $state<string | null>(null);

	// Live-refresh while a scrape is in flight (e.g. a just-added URL). The page hydrates from an
	// SSR snapshot and otherwise only re-fetches on user actions, so a scrape that finishes after
	// load would show "No price yet" until manual reload. Mirrors the dashboard's pending-poll.
	const POLL_INTERVAL_MS = 3000;
	const MAX_POLLS = 20; // hard cap (~60s) so a persistently failing URL can't poll forever
	const awaitingScrape = $derived(isAwaitingScrape(product));

	// The component is reused between products: each one starts on the loader's 7 days.
	$effect(() => {
		void productId;
		historyRequest++;
		historyDays = 7;
		historyLoading = false;
		showAlertModal = showEditModal = showDeleteConfirm = showAddUrlModal = addToBasketOpen = false;
		challengeUrlId = null;
		shippingUrl = null;
	});

	/** Refetches a product after a change to it, unless the user has moved on to another one. */
	async function reload(id: string) {
		const fresh = await api.getProduct(id);
		if (id === productId) product = fresh;
	}

	async function refreshProduct() {
		const id = productId;
		const request = historyRequest;
		try {
			const [refreshed, history] = await Promise.all([
				api.getProduct(id),
				api.getPriceHistory(id, historyDays)
			]);
			if (id !== productId) return;
			product = refreshed;
			if (request === historyRequest) priceHistory = history;
		} catch {
			// transient — leave current state in place; the next push/poll will retry
		}
	}

	const reloadLive = coalesce(refreshProduct);
	onDestroy(reloadLive.cancel);

	// Live updates: refetch when this product's scrape completes (ignore pings for other
	// products), with a capped fallback poll while SSE is down and a scrape is still awaited.
	$effect(() =>
		liveRefresh({
			matches: (evt) => evt.type === 'scrape-completed' && evt.productId === productId,
			refresh: reloadLive,
			shouldPoll: () => awaitingScrape,
			intervalMs: POLL_INTERVAL_MS,
			maxPolls: MAX_POLLS
		})
	);

	const bestPriceUrlId = $derived(findBestPriceUrlId(product));

	const historyPointCount = $derived(priceHistory?.history?.length ?? 0);

	async function handleHistoryDaysChange(days: number) {
		const request = ++historyRequest;
		historyDays = days;
		historyLoading = true;
		try {
			const history = await api.getPriceHistory(productId, days);
			if (request === historyRequest) priceHistory = history;
		} catch {
			if (request === historyRequest) toast.error('Failed to load price history');
		} finally {
			if (request === historyRequest) historyLoading = false;
		}
	}

	async function handleCreateAlert(targetPrice: number, condition: AlertCondition, inStockOnly: boolean) {
		const id = productId;
		// A failed create propagates to AlertForm, which shows it next to the fields.
		const created = await api.createAlert(id, targetPrice, condition, inStockOnly);
		if (id === productId) showAlertModal = false;
		// The response carries the created alert — append it instead of refetching the product.
		if (product?.id === id) {
			product = {
				...product,
				alerts: [
					...product.alerts,
					{
						id: created.id,
						targetPrice: created.targetPrice,
						condition: created.condition,
						active: created.active,
						lastTriggered: created.lastTriggered,
						currency: created.currency,
						hasCurrencyMismatch: created.hasCurrencyMismatch,
						inStockOnly: created.inStockOnly
					}
				]
			};
		}
		toast.success('Alert created');
	}

	async function handleRedenominateAlert(alertId: string, targetPrice: number) {
		if (!product) return;
		// The server re-reads the product's currency and refuses if it no longer matches what we
		// were showing, so send the currency the user actually saw rather than assuming it held.
		const updated = await api.redenominateAlert(alertId, targetPrice, product.currency);
		product = {
			...product,
			alerts: product.alerts.map((a) =>
				a.id === alertId
					? {
							...a,
							targetPrice: updated.targetPrice,
							currency: updated.currency,
							hasCurrencyMismatch: updated.hasCurrencyMismatch
						}
					: a
			)
		};
		toast.success(`Alert target set in ${updated.currency}`);
	}

	async function handleToggleAlert(alertId: string) {
		const alert = product?.alerts.find((a) => a.id === alertId);
		if (!product || !alert) return;
		try {
			const updated = await api.setAlertActive(alertId, !alert.active);
			product = {
				...product,
				alerts: product.alerts.map((a) => (a.id === alertId ? { ...a, active: updated.active } : a))
			};
			toast.success(updated.active ? 'Alert resumed' : 'Alert paused');
		} catch (err) {
			toast.error(err instanceof Error ? err.message : 'Failed to update alert');
		}
	}

	async function handleDeleteAlert(alertId: string) {
		try {
			await api.deleteAlert(alertId);
			if (product) {
				product = { ...product, alerts: product.alerts.filter((a) => a.id !== alertId) };
			}
			toast.success('Alert deleted');
		} catch {
			toast.error('Failed to delete alert');
		}
	}

	async function handleEditProduct(data: {
		name?: string;
		imageUrl?: string;
		status?: import('#lib/api/client.ts').ProductStatus;
		customFields?: import('#lib/api/client.ts').CustomField[];
		checkIntervalMinutes?: number | null;
	}) {
		const id = productId;
		try {
			await api.updateProduct(id, data);
			if (id === productId) showEditModal = false;
			await reload(id);
			toast.success('Product updated');
		} catch (err) {
			toast.error(err instanceof Error ? err.message : 'Failed to update product');
		}
	}

	async function handleDeleteProduct() {
		const id = productId;
		try {
			await api.deleteProduct(id);
			toast.success('Product deleted');
			if (id === productId) goto(resolve('dashboard'));
		} catch (err) {
			toast.error(err instanceof Error ? err.message : 'Failed to delete product');
		}
	}

	async function handleAddUrl(url: string) {
		const id = productId;
		// A failed add propagates to AddUrlModal, which shows it inline and re-enables the form.
		await api.addProductUrl(id, url);
		if (id === productId) showAddUrlModal = false;
		toast.success('URL added');
		try {
			await reload(id);
		} catch {
			// The URL was added; the live refresh picks it up.
		}
	}

	async function handleRemoveUrl(urlId: string) {
		const id = productId;
		if (!product) return;
		try {
			await api.removeProductUrl(id, urlId);
			await reload(id);
			toast.success('URL removed');
		} catch {
			toast.error('Failed to remove URL');
		}
	}

	async function handleRetryScrape(urlId: string) {
		try {
			await api.retryScrapeProductUrl(productId, urlId);
			toast.success('Scrape retry triggered');
		} catch {
			toast.error('Failed to retry scrape');
		}
	}

	async function handleChallengeSolved() {
		const id = productId;
		challengeUrlId = null;
		try {
			await reload(id);
		} catch {
			// The live refresh picks the new state up.
		}
	}

	async function handleResumeUrl(urlId: string) {
		const id = productId;
		try {
			await api.resumeProductUrl(id, urlId);
			await reload(id);
			toast.success('URL monitoring resumed');
		} catch {
			toast.error('Failed to resume URL');
		}
	}

	async function handleAddToGroup(groupId: string) {
		const id = productId;
		if (!groupId) return;
		try {
			await api.addProductToComparisonGroup(groupId, id);
			const [groupsData] = await Promise.all([api.getComparisonGroups(), reload(id)]);
			comparisonGroups = groupsData.items;
			toast.success('Added to comparison group');
		} catch {
			toast.error('Failed to add to group');
		}
	}

	async function handleRemoveFromGroup() {
		const id = productId;
		if (!product?.comparisonGroupId) return;
		try {
			await api.removeProductFromComparisonGroup(product.comparisonGroupId, id);
			const [groupsData] = await Promise.all([api.getComparisonGroups(), reload(id)]);
			comparisonGroups = groupsData.items;
			toast.success('Removed from comparison group');
		} catch {
			toast.error('Failed to remove from group');
		}
	}

	async function handleAddTag(tagId: string) {
		const id = productId;
		try {
			await api.addTagToProduct(id, tagId);
			// The full tag object is already in the loaded tag list — attach it locally.
			const tag = tags.items.find((t) => t.id === tagId);
			if (product?.id === id && tag) {
				product = { ...product, tags: [...product.tags, { id: tag.id, name: tag.name, color: tag.color }] };
			} else {
				await reload(id);
			}
		} catch {
			toast.error('Failed to add tag');
		}
	}

	async function handleRemoveTag(tagId: string) {
		const id = productId;
		try {
			await api.removeTagFromProduct(id, tagId);
			if (product?.id === id) {
				product = { ...product, tags: product.tags.filter((t) => t.id !== tagId) };
			}
		} catch {
			toast.error('Failed to remove tag');
		}
	}

	function getStatusBadgeClass(status: string) {
		switch (status) {
			case 'active':
				return 'bg-brand-light dark:bg-brand-dark/30 text-brand dark:text-brand-muted';
			case 'error':
				return 'bg-danger/15 text-danger';
			case 'paused':
				return 'bg-warning/15 text-warning';
			default:
				return 'bg-gray-100 dark:bg-gray-700 text-gray-800 dark:text-gray-200';
		}
	}
</script>

<svelte:head>
	<title>{product?.name ?? 'Product'} - Ophi</title>
</svelte:head>

{#if product}
	<div>
		<!-- Breadcrumb -->
		<nav
			class="flex items-center gap-1 text-sm text-gray-500 dark:text-gray-400 mb-4"
			data-testid="breadcrumbs"
		>
			<a
				href={resolve('dashboard')}
				class="tap-area hover:text-brand dark:hover:text-brand-muted transition-colors">Dashboard</a
			>
			<ChevronRight size={14} />
			<span class="text-gray-900 dark:text-white truncate max-w-xs">{product.name}</span>
		</nav>

		<!-- Out of Stock Banner -->
		{#if product.isOutOfStock}
			<div
				class="flex items-center gap-3 p-4 mb-6 bg-danger/10 border border-danger/30 rounded-xl"
				data-testid="out-of-stock-banner"
				in:fly={{ y: 8, duration: 200 }}
			>
				<PackageX size={20} class="text-danger shrink-0" />
				<div>
					<p class="text-sm font-medium text-danger">
						This product is out of stock
					</p>
					<p class="text-xs text-danger mt-0.5">
						All tracked URLs report this product as unavailable. The last known price is preserved.
					</p>
				</div>
			</div>
		{/if}

		<!-- Price Anomaly Banner -->
		{#if product.hasPriceAnomaly}
			<div
				class="flex items-center gap-3 p-4 mb-6 bg-warning/10 border border-warning/30 rounded-xl"
				data-testid="anomaly-banner"
				in:fly={{ y: 8, duration: 200 }}
			>
				<TriangleAlert size={20} class="text-warning shrink-0" />
				<div>
					<p class="text-sm font-medium text-warning">
						Price anomaly detected
					</p>
					<p class="text-xs text-warning mt-0.5">
						The latest price change exceeded the anomaly threshold. This may indicate a data issue
						or an unusual price swing.
					</p>
				</div>
			</div>
		{/if}

		<ProductHero {product}>
			{#snippet actions()}
				<!-- A snippet does not keep the outer {#if product} narrowing for TypeScript. -->
				{#if product}
					{#if product.urls && product.urls.length > 1}
						<span
							class="text-sm font-medium text-gray-600 dark:text-gray-300 bg-white dark:bg-gray-800 border border-gray-200 dark:border-gray-700 px-3 py-1 rounded-full"
						>
							Tracking {product.urls.length} stores
						</span>
					{:else}
						<a
							href={product.affiliateUrl ?? product.url}
							target="_blank"
							rel="noopener noreferrer external"
							class="text-sm font-medium text-brand dark:text-brand-muted hover:text-brand-hover dark:hover:text-brand-muted bg-brand-light dark:bg-brand-dark/20 px-3 py-1 rounded-full flex items-center gap-1.5 transition-colors tap-area"
						>
							View on store
							<ExternalLink size={14} />
						</a>
					{/if}
					{#if product.status !== 'pending'}
						<button
							onclick={() => (showEditModal = true)}
							class="flex min-h-11 min-w-11 items-center justify-center text-gray-400 hover:text-gray-600 dark:hover:text-gray-300 hover:bg-gray-100 dark:hover:bg-gray-700 rounded-lg"
							aria-label="Edit product"
							title="Edit product"
						>
							<Pencil size={18} />
						</button>
					{/if}
					<span
						data-testid="product-status"
						class="px-2.5 py-1 text-xs font-medium rounded-full {getStatusBadgeClass(
							product.status
						)}"
					>
						{formatStatus(product.status)}
					</span>
				{/if}
			{/snippet}
		</ProductHero>

		<!-- Statistics -->
		<PriceStats {product} {bestPriceUrlId} />

		<!-- Detail sections: two columns on desktop (main = price-focused, rail = metadata) -->
		<div class="grid grid-cols-1 lg:grid-cols-3 gap-6 items-start">
			<!-- Main column -->
			<div class="lg:col-span-2">
				<!-- Price History Chart -->
				<div in:fly={{ y: 8, duration: 200, delay: 60 }}>
					<SectionCard title="Price History" icon={TrendIcon}>
						{#snippet action()}
							<div class="-my-2 flex gap-1">
								{#each [7, 30, 90, 365] as days (days)}
									<button
										onclick={() => handleHistoryDaysChange(days)}
										class="min-h-11 min-w-11 px-3 text-sm rounded-md {historyDays === days
											? 'bg-brand text-white'
											: 'bg-gray-100 dark:bg-gray-700 text-gray-700 dark:text-gray-300 hover:bg-gray-200 dark:hover:bg-gray-600'}"
									>
										{days === 365 ? '1y' : `${days}d`}
									</button>
								{/each}
							</div>
						{/snippet}
						{#if historyPointCount < 2}
							<div
								class="h-64 flex flex-col items-center justify-center text-gray-400 dark:text-gray-500"
								data-testid="chart-empty-state"
							>
								<TrendIcon size={48} class="mb-3 opacity-40" />
								<p class="text-sm font-medium">Start tracking to see price trends</p>
								<p class="text-xs mt-1">Price data will appear here after the first check</p>
							</div>
						{:else}
							<PriceChart
								history={priceHistory?.history ?? []}
								currency={product.currency}
								urlHistories={priceHistory?.urlHistories}
								loading={historyLoading}
							/>
						{/if}
					</SectionCard>
				</div>

				<!-- Store URLs Section -->
				{#if product.urls}
					<div in:fly={{ y: 8, duration: 200, delay: 90 }}>
						<SectionCard title="Store URLs" icon={Link} bodyClass="p-4 space-y-2">
							{#snippet action()}
								<button
									onclick={() => (showAddUrlModal = true)}
									class="min-h-11 px-3 text-sm font-medium text-white bg-brand rounded-md hover:bg-brand-hover flex items-center gap-1"
								>
									<Plus size={16} />
									Add URL
								</button>
							{/snippet}
							{#each product.urls as productUrl (productUrl.id)}
								<ProductUrlCard
									{productUrl}
									canDelete={product.urls.length > 1}
									isBestPrice={product.urls.length > 1 && productUrl.id === bestPriceUrlId}
									isBuiltInStore={isBuiltInStoreUrl(pageData.stores, productUrl.url)}
									{showLandedPrices}
									hasShippingRate={findShippingRate(shippingRates, productUrl.url) !== undefined}
									onEditShipping={(u) => (shippingUrl = u)}
									onDelete={handleRemoveUrl}
									onRetry={handleRetryScrape}
									onResume={handleResumeUrl}
									onSolveChallenge={pageData.challengeAvailable
										? (urlId) => (challengeUrlId = urlId)
										: undefined}
								/>
							{/each}
						</SectionCard>
					</div>
				{/if}

				<!-- Scrape History — diagnostic and collapsed, so it comes last in the main column. -->
				{#key productId}
					<ScrapeHistory {productId} currency={product.currency} />
				{/key}
			</div>
			<!-- Right rail. Not sticky: with the alerts in it the rail can be taller than the
			     viewport, and a sticky rail then hides its lower cards until the page ends. -->
			<div class="lg:col-span-1" data-testid="product-rail">
				<!-- Alerts — in the rail, so the main column holds the price and the rail what acts on it -->
				<div in:fly={{ y: 8, duration: 200, delay: 120 }}>
					<SectionCard title="Price Alerts" icon={Bell}>
						{#snippet action()}
							<button
								onclick={() => (showAlertModal = true)}
								class="min-h-11 px-3 text-sm font-medium text-white bg-brand rounded-md hover:bg-brand-hover flex items-center gap-1"
							>
								<BellPlus size={16} />
								Create Alert
							</button>
						{/snippet}
						<AlertList
							alerts={product.alerts}
							productCurrency={product.currency}
							productCurrentPrice={product.currentPrice}
							onDelete={handleDeleteAlert}
							onRedenominate={handleRedenominateAlert}
							onToggleActive={handleToggleAlert}
						/>
					</SectionCard>
				</div>

				<!-- Custom Fields -->
				{#if product.customFields && product.customFields.length > 0}
					<div in:fly={{ y: 8, duration: 200, delay: 60 }}>
						<SectionCard title="Custom Fields" icon={ListTree} testid="custom-fields-section">
							<table class="w-full text-sm">
								<tbody>
									{#each product.customFields as field (field.name)}
										<tr class="border-b border-gray-100 dark:border-gray-700 last:border-0">
											<td class="py-2 pr-4 font-medium text-gray-600 dark:text-gray-400 w-1/3">
												{field.name}
											</td>
											<td class="py-2 text-gray-900 dark:text-white">{field.value}</td>
										</tr>
									{/each}
								</tbody>
							</table>
						</SectionCard>
					</div>
				{/if}

				<!-- Comparison Group Section -->
				<div in:fly={{ y: 8, duration: 200, delay: 120 }}>
					<SectionCard title="Comparison Group" icon={Scale}>
						<ComparisonGroupPanel
							groups={comparisonGroups}
							currentGroupId={product.comparisonGroupId}
							onAdd={handleAddToGroup}
							onRemove={handleRemoveFromGroup}
						/>
					</SectionCard>
				</div>

				<!-- Basket Section -->
				<div in:fly={{ y: 8, duration: 200, delay: 150 }}>
					<SectionCard title="Basket" icon={ShoppingBasket}>
						<div class="flex items-center justify-between gap-3">
							<p class="text-sm text-gray-500 dark:text-gray-400">
								Buy it together with other products and compare totals per store.
							</p>
							<button
								onclick={() => (addToBasketOpen = true)}
								class="shrink-0 whitespace-nowrap min-h-11 px-3 text-sm font-medium text-brand dark:text-brand-muted hover:bg-brand-light dark:hover:bg-brand-dark/30 rounded-md"
							>
								Add to basket
							</button>
						</div>
					</SectionCard>
				</div>
			</div>
		</div>

		<!-- Danger Zone — collapsed, and last so the one destructive action is not prominent -->
		<div class="mt-6" in:fly={{ y: 8, duration: 200, delay: 150 }}>
			<SectionCard
				title="Danger Zone"
				icon={TriangleAlert}
				collapsible
				open={false}
				accent="danger"
				testid="danger-zone"
			>
				<div class="flex items-center justify-between gap-4">
					<div>
						<p class="font-medium text-gray-900 dark:text-white">Delete this product</p>
						<p class="text-sm text-gray-500 dark:text-gray-400">
							This will permanently delete the product and all its price history.
						</p>
					</div>
					<button
						onclick={() => (showDeleteConfirm = true)}
						class="shrink-0 whitespace-nowrap px-4 min-h-11 text-sm font-medium text-white bg-danger-solid rounded-md hover:bg-danger-solid-hover"
					>
						Delete Product
					</button>
				</div>
			</SectionCard>
		</div>
	</div>

	<!-- Edit Modal -->
	<ProductEditModal
		isOpen={showEditModal}
		{product}
		availableTags={tags.items}
		onClose={() => (showEditModal = false)}
		onSave={handleEditProduct}
		onAddTag={handleAddTag}
		onRemoveTag={handleRemoveTag}
	/>

	<!-- Alert Modal -->
	<AlertModal
		isOpen={showAlertModal}
		productName={product.name}
		currentPrice={product.currentPrice}
		currency={product.currency}
		existingAlerts={product.alerts}
		onClose={() => (showAlertModal = false)}
		onSave={handleCreateAlert}
	/>

	<ShippingRateModal
		isOpen={shippingUrl !== null}
		rate={shippingRate}
		prefill={shippingUrl
			? { host: shippingHost(shippingUrl.url), currency: shippingUrl.currency }
			: null}
		onClose={() => (shippingUrl = null)}
		onSaved={handleShippingSaved}
	/>

	<!-- Add URL Modal -->
	<AddUrlModal
		isOpen={showAddUrlModal}
		onClose={() => (showAddUrlModal = false)}
		onSave={handleAddUrl}
	/>

	{#if challengeUrlId}
		<ChallengeModal
			isOpen
			{productId}
			urlId={challengeUrlId}
			onClose={() => (challengeUrlId = null)}
			onSolved={handleChallengeSolved}
		/>
	{/if}

	<AddToBasketModal
		open={addToBasketOpen}
		productIds={[product.id]}
		onClose={() => (addToBasketOpen = false)}
	/>

	<!-- Delete Confirmation Modal -->
	<ConfirmModal
		isOpen={showDeleteConfirm}
		title="Delete Product"
		message="Are you sure you want to delete this product? This action cannot be undone and all price history will be lost."
		confirmText="Delete"
		onConfirm={handleDeleteProduct}
		onCancel={() => (showDeleteConfirm = false)}
	/>
{/if}
