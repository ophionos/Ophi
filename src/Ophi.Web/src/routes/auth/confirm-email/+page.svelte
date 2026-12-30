<script lang="ts">
	import { page } from '$app/state';
	import { resolve } from '$app/paths';
	import { api } from '#lib/api/client.ts';
	import { LoaderCircle } from 'lucide-svelte';
	import OphiLogo from '#lib/components/shared/OphiLogo.svelte';
	import ThemeToggle from '#lib/components/shared/ThemeToggle.svelte';
	import FormError from '#lib/components/shared/FormError.svelte';

	let token = $derived(page.url.searchParams.get('token') ?? '');
	let error = $state('');
	let loading = $state(false);
	let confirmedEmail = $state('');

	// Confirms only on a click: mail link scanners open links, and some run scripts.
	async function handleConfirm() {
		error = '';
		loading = true;
		try {
			const result = await api.confirmEmailChange(token);
			confirmedEmail = result.email;
		} catch (err) {
			error = err instanceof Error ? err.message : 'Something went wrong';
		} finally {
			loading = false;
		}
	}
</script>

<svelte:head>
	<title>Confirm Email - Ophi</title>
</svelte:head>

<!-- Theme toggle in top-right corner -->
<div class="fixed top-4 right-4 z-50">
	<ThemeToggle />
</div>

<div class="min-h-screen bg-gray-50 dark:bg-gray-900 flex items-center justify-center py-12 px-4">
	<div class="max-w-md w-full">
		<div class="text-center mb-8">
			<a
				href={resolve('/')}
				class="inline-flex min-h-11 items-center gap-2 text-2xl font-bold text-brand dark:text-brand-muted"
			>
				<OphiLogo size={32} class="rounded" />
				Ophi
			</a>
			<h2 class="mt-4 text-2xl font-semibold text-gray-900 dark:text-white">
				Confirm your email
			</h2>
		</div>

		<div class="bg-surface-1 border border-gray-200 dark:border-gray-700 py-8 px-6 rounded-xl space-y-6">
			{#if confirmedEmail}
				<div
					class="p-4 bg-success/10 border border-success/30 rounded-lg text-sm text-success"
					data-testid="success-message"
				>
					<strong>{confirmedEmail}</strong> is confirmed. Sign in with it from now on.
				</div>

				<p class="text-center text-sm text-gray-600 dark:text-gray-400">
					<a
						href={resolve('dashboard')}
						class="text-brand dark:text-brand-muted hover:text-brand dark:hover:text-brand-muted font-medium"
					>
						Continue to Ophi
					</a>
				</p>
			{:else if !token}
				<FormError
					variant="box"
					message="This confirmation link is incomplete. Open the link from your email again."
				/>
			{:else}
				{#if error}
					<FormError variant="box" message={error} />
				{/if}

				<p class="text-sm text-gray-600 dark:text-gray-400">
					Confirm that this address belongs to your Ophi account.
				</p>

				<button
					type="button"
					onclick={handleConfirm}
					disabled={loading}
					class="w-full py-2 px-4 bg-brand text-white rounded-lg hover:bg-brand-hover disabled:opacity-50 disabled:cursor-not-allowed flex items-center justify-center gap-2"
				>
					{#if loading}
						<LoaderCircle size={18} class="animate-spin" />
					{/if}
					Confirm email
				</button>
			{/if}
		</div>
	</div>
</div>
