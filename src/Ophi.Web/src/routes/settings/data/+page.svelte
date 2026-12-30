<script lang="ts">
	import { api, type ImportProductsResponse } from '#lib/api/client.ts';
	import { LoaderCircle, Download, FileUp } from 'lucide-svelte';
	import { toast } from '#lib/stores/toast.svelte.ts';
	import { downloadBlob } from '#lib/utils/download.ts';
	import BackupCard from '#lib/components/settings/BackupCard.svelte';

	let exportLoading = $state(false);
	let importLoading = $state(false);
	let importFileInput = $state<HTMLInputElement | null>(null);
	let importErrors = $state<string[]>([]);
	/** What the chosen file would do; nothing is saved until the user confirms. */
	let pending = $state<{ file: File; preview: ImportProductsResponse } | null>(null);

	async function handleExportProducts(format: 'csv' | 'json') {
		exportLoading = true;
		try {
			const response = await api.exportProducts(format);
			const blob = await response.blob();
			downloadBlob(blob, `ophi-products.${format}`);
			toast.success(`Products exported as ${format.toUpperCase()}`);
		} catch (err) {
			toast.error(err instanceof Error ? err.message : 'Failed to export products');
		} finally {
			exportLoading = false;
		}
	}

	const counts = (r: ImportProductsResponse) =>
		[
			`${r.added} added`,
			...(r.skipped > 0 ? [`${r.skipped} skipped (already tracked)`] : []),
			...(r.errors.length > 0 ? [`${r.errors.length} ${r.errors.length === 1 ? 'problem' : 'problems'}`] : [])
		].join(', ');

	async function handlePreviewImport(e: Event) {
		const input = e.target as HTMLInputElement;
		const file = input.files?.[0];
		if (!file) return;
		pending = null;
		await run(async () => {
			const preview = await api.importProducts(file, { preview: true });
			pending = { file, preview };
			importErrors = preview.errors;
		});
		input.value = '';
	}

	async function handleConfirmImport() {
		const file = pending?.file;
		if (!file) return;
		await run(async () => {
			const result = await api.importProducts(file);
			pending = null;
			importErrors = result.errors;
			toast.success(`Import complete: ${counts(result)}`);
		});
	}

	async function run(action: () => Promise<void>) {
		importLoading = true;
		importErrors = [];
		try {
			await action();
		} catch (err) {
			toast.error(err instanceof Error ? err.message : 'Failed to import products');
		} finally {
			importLoading = false;
		}
	}
</script>

<svelte:head>
	<title>Data Import / Export - Ophi</title>
</svelte:head>

<div class="bg-white dark:bg-gray-800 p-4 rounded-lg border border-gray-200 dark:border-gray-700 space-y-3">
	<div>
		<p class="text-sm font-medium text-gray-900 dark:text-white">Import / Export Products</p>
		<p class="text-xs text-gray-500 dark:text-gray-400">
			Bulk import from CSV or export your watchlist for backup
		</p>
	</div>

	<div class="flex flex-wrap gap-2">
		<button
			onclick={() => handleExportProducts('csv')}
			disabled={exportLoading}
			class="flex items-center gap-1.5 px-3 min-h-11 text-sm font-medium text-gray-700 dark:text-gray-300 bg-gray-100 dark:bg-gray-700 hover:bg-gray-200 dark:hover:bg-gray-600 rounded-md disabled:opacity-50 transition-colors"
		>
			{#if exportLoading}
				<LoaderCircle size={14} class="animate-spin" />
			{:else}
				<Download size={14} />
			{/if}
			Export CSV
		</button>
		<button
			onclick={() => handleExportProducts('json')}
			disabled={exportLoading}
			class="flex items-center gap-1.5 px-3 min-h-11 text-sm font-medium text-gray-700 dark:text-gray-300 bg-gray-100 dark:bg-gray-700 hover:bg-gray-200 dark:hover:bg-gray-600 rounded-md disabled:opacity-50 transition-colors"
		>
			<Download size={14} />
			Export JSON
		</button>
		<button
			onclick={() => importFileInput?.click()}
			disabled={importLoading}
			class="flex items-center gap-1.5 px-3 min-h-11 text-sm font-medium text-gray-700 dark:text-gray-300 bg-gray-100 dark:bg-gray-700 hover:bg-gray-200 dark:hover:bg-gray-600 rounded-md disabled:opacity-50 transition-colors"
		>
			{#if importLoading}
				<LoaderCircle size={14} class="animate-spin" />
			{:else}
				<FileUp size={14} />
			{/if}
			Import CSV
		</button>
		<input
			type="file"
			accept=".csv"
			class="hidden"
			bind:this={importFileInput}
			onchange={handlePreviewImport}
		/>
	</div>

	{#if pending}
		<div
			role="status"
			class="p-3 rounded-md border border-gray-200 dark:border-gray-700 bg-surface-field text-sm text-gray-700 dark:text-gray-200 space-y-2"
		>
			<p>Nothing is saved yet. Importing {pending.file.name} would give: {counts(pending.preview)}.</p>
			<div class="flex gap-2">
				{#if pending.preview.added > 0}
					<button
						onclick={handleConfirmImport}
						disabled={importLoading}
						class="px-3 min-h-11 text-sm font-medium text-white bg-brand hover:bg-brand-hover rounded-md disabled:opacity-50"
					>
						Import
					</button>
				{/if}
				<button
					onclick={() => {
						pending = null;
						importErrors = [];
					}}
					disabled={importLoading}
					class="px-3 min-h-11 text-sm font-medium rounded-md border border-gray-300 dark:border-gray-600 disabled:opacity-50"
				>
					{pending.preview.added > 0 ? 'Cancel' : 'Close'}
				</button>
			</div>
		</div>
	{/if}

	{#if importErrors.length > 0}
		<!-- Focusable so that a long list scrolls from the keyboard. -->
		<!-- svelte-ignore a11y_no_noninteractive_tabindex -->
		<ul
			aria-label="Import errors"
			tabindex="0"
			class="max-h-48 overflow-y-auto rounded-md border border-warning/30 bg-warning/10 px-3 py-2 text-sm text-warning space-y-1"
		>
			{#each importErrors as reason, i (i)}
				<li class="wrap-break-word">{reason}</li>
			{/each}
		</ul>
	{/if}

	<p class="text-xs text-gray-400 dark:text-gray-500">
		CSV format: <code class="bg-gray-100 dark:bg-gray-700 px-1 rounded">url,name,target_price,currency,tags</code>. Only <code class="bg-gray-100 dark:bg-gray-700 px-1 rounded">url</code> is required.
	</p>
</div>

<div class="mt-3">
	<BackupCard />
</div>
