<script lang="ts">
	import { Download, FileUp, LoaderCircle } from 'lucide-svelte';
	import { api, type BackupImportResult } from '#lib/api/client.ts';
	import { downloadBlob } from '#lib/utils/download.ts';
	import FormError from '#lib/components/shared/FormError.svelte';

	let exporting = $state(false);
	let importing = $state(false);
	let result = $state<BackupImportResult | null>(null);
	/** What the chosen file would do; nothing is saved until the user confirms. */
	let pending = $state<{ file: File; preview: BackupImportResult } | null>(null);
	let error = $state('');

	async function handleExport() {
		exporting = true;
		error = '';
		try {
			const response = await api.exportBackup();
			const disposition = response.headers.get('Content-Disposition') ?? '';
			const name = /filename="?([^";]+)"?/.exec(disposition)?.[1] ?? 'ophi-backup.json';
			downloadBlob(await response.blob(), name);
		} catch (err) {
			error = err instanceof Error ? err.message : 'Failed to download backup';
		} finally {
			exporting = false;
		}
	}

	async function handlePreview(e: Event) {
		const input = e.currentTarget as HTMLInputElement;
		const file = input.files?.[0];
		if (!file) return;
		result = null;
		pending = null;
		await run(async () => {
			pending = { file, preview: await api.importBackup(file, { preview: true }) };
		});
		input.value = '';
	}

	async function handleConfirm() {
		const file = pending?.file;
		if (!file) return;
		await run(async () => {
			result = await api.importBackup(file);
			pending = null;
		});
	}

	async function run(action: () => Promise<void>) {
		importing = true;
		error = '';
		try {
			await action();
		} catch (err) {
			error = err instanceof Error ? err.message : 'Failed to restore backup';
		} finally {
			importing = false;
		}
	}
</script>

{#snippet summary(r: BackupImportResult)}
	<p>
		{r.productsAdded} products added{#if r.productsSkipped > 0}, {r.productsSkipped}
			already tracked (skipped){/if}. {r.pricePointsAdded} price points, {r.alertsAdded}
		alerts, {r.tagsAdded} tags, {r.comparisonGroupsAdded} comparison groups and {r.storesAdded}
		stores added{#if r.storesKept > 0} ({r.storesKept} existing kept){/if}{#if r.shippingRatesRestored > 0}, {r.shippingRatesRestored} shipping rates restored{/if}{#if r.basketsRestored > 0}, {r.basketsRestored} baskets restored{/if}{#if r.basketAlertsAdded > 0}, {r.basketAlertsAdded} basket alerts added{/if}.
		{r.settingsRestored ? 'Settings restored.' : ''}
	</p>
	{#each r.warnings as warning, i (i)}
		<p class="text-warning">{warning}</p>
	{/each}
{/snippet}

<div
	class="bg-surface-1 p-4 rounded-lg border border-gray-200 dark:border-gray-700 space-y-3"
	data-testid="backup-card"
>
	<div>
		<p class="text-sm font-medium text-gray-900 dark:text-white">Full account backup</p>
		<p class="text-xs text-gray-500 dark:text-gray-400">
			One file with your settings, tags, comparison groups, store configurations, products, full price
			history and alerts. Passwords, API keys, notification channel links and outbound webhooks are
			never included — re-enter those after a restore.
		</p>
	</div>

	<div class="flex flex-wrap gap-2">
		<button
			onclick={handleExport}
			disabled={exporting}
			class="inline-flex items-center gap-2 px-3 min-h-11 text-sm font-medium text-white bg-brand hover:bg-brand-hover rounded-md disabled:opacity-50"
		>
			{#if exporting}<LoaderCircle size={16} class="animate-spin" />{:else}<Download size={16} />{/if}
			Download backup
		</button>
		<label
			class="inline-flex items-center gap-2 px-3 min-h-11 text-sm font-medium rounded-md border border-gray-300 dark:border-gray-600 text-gray-700 dark:text-gray-200 hover:bg-gray-50 dark:hover:bg-gray-700 cursor-pointer {importing
				? 'opacity-50 pointer-events-none'
				: ''}"
		>
			{#if importing}<LoaderCircle size={16} class="animate-spin" />{:else}<FileUp size={16} />{/if}
			Restore from backup
			<input
				type="file"
				accept="application/json,application/gzip,.json,.gz"
				class="sr-only"
				aria-label="Restore from a backup file"
				onchange={handlePreview}
				disabled={importing}
			/>
		</label>
	</div>

	<p class="text-xs text-gray-400 dark:text-gray-500">
		Restoring only adds: existing products, tags, groups and stores are kept, never overwritten. Settings
		are restored only into an account that has no products yet.
	</p>

	{#if error}
		<FormError variant="box" message={error} />
	{/if}

	{#if pending}
		<div
			role="status"
			class="p-3 rounded-md border border-gray-200 dark:border-gray-700 bg-surface-field text-sm text-gray-700 dark:text-gray-200 space-y-1"
		>
			<p class="font-medium">Nothing is saved yet. Restoring {pending.file.name} would give:</p>
			{@render summary(pending.preview)}
			<div class="flex gap-2 pt-2">
				<button
					onclick={handleConfirm}
					disabled={importing}
					class="px-3 min-h-11 text-sm font-medium text-white bg-brand hover:bg-brand-hover rounded-md disabled:opacity-50"
				>
					Restore
				</button>
				<button
					onclick={() => (pending = null)}
					disabled={importing}
					class="px-3 min-h-11 text-sm font-medium rounded-md border border-gray-300 dark:border-gray-600 disabled:opacity-50"
				>
					Cancel
				</button>
			</div>
		</div>
	{/if}

	{#if result}
		<div
			role="status"
			class="p-3 rounded-md bg-success/10 border border-success/30 text-sm text-success space-y-1"
		>
			{@render summary(result)}
		</div>
	{/if}
</div>
