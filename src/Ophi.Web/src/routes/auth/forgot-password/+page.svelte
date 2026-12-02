<script lang="ts">
	import { resolve } from '$app/paths';
	import { api, ApiError } from '#lib/api/client.ts';
	import { toast } from '#lib/stores/toast.svelte.ts';
	import { LoaderCircle } from 'lucide-svelte';
	import OphiLogo from '#lib/components/shared/OphiLogo.svelte';
	import ThemeToggle from '#lib/components/shared/ThemeToggle.svelte';
	import FormError from '#lib/components/shared/FormError.svelte';

	let email = $state('');
	let error = $state('');
	let fieldErrors = $state<Record<string, string[]>>({});
	let loading = $state(false);
	let submitted = $state(false);

	function getFieldError(field: string): string[] {
		return fieldErrors[field] ?? [];
	}

	async function handleSubmit(e: Event) {
		e.preventDefault();
		loading = true;
		error = '';
		fieldErrors = {};

		try {
			await api.forgotPassword(email);
			submitted = true;
			toast.success('Reset link sent!');
		} catch (err) {
			if (err instanceof ApiError && err.hasFieldErrors()) {
				fieldErrors = err.details;
			} else {
				error = err instanceof Error ? err.message : 'Something went wrong';
			}
		} finally {
			loading = false;
		}
	}
</script>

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
				Reset your password
			</h2>
		</div>

		<div class="bg-surface-1 border border-gray-200 dark:border-gray-700 py-8 px-6 rounded-xl">
			{#if submitted}
				<div
					class="p-4 bg-success/10 border border-success/30 rounded-lg text-sm text-success"
					data-testid="success-message"
				>
					If an account with that email exists, a password reset link has been sent. Please
					check your inbox.
				</div>

				<p class="mt-6 text-center text-sm text-gray-600 dark:text-gray-400">
					<a
						href={resolve('auth/login')}
						class="text-brand dark:text-brand-muted hover:text-brand dark:hover:text-brand-muted font-medium"
					>
						Back to sign in
					</a>
				</p>
			{:else}
				<form onsubmit={handleSubmit} class="space-y-6">
					{#if error}
						<FormError variant="box" message={error} />
					{/if}

					<p class="text-sm text-gray-600 dark:text-gray-400">
						Enter your email address and we'll send you a link to reset your password.
					</p>

					<div>
						<label
							for="email"
							class="block text-sm font-medium text-gray-700 dark:text-gray-300 mb-1"
						>
							Email address
						</label>
						<input
							type="email"
							id="email"
							bind:value={email}
							required
							class="w-full px-3 min-h-11 border rounded-lg bg-surface-field text-gray-900 dark:text-white focus:ring-2 focus:ring-brand focus:border-transparent {getFieldError(
								'email'
							).length > 0
								? 'border-danger bg-danger/10'
								: 'border-gray-300 dark:border-gray-600'}"
						/>
						{#if getFieldError('email').length > 0}
							<div role="alert">
								<ul class="mt-1 text-xs text-danger">
									{#each getFieldError('email') as err, i (i)}
										<li>{err}</li>
									{/each}
								</ul>
							</div>
						{/if}
					</div>

					<button
						type="submit"
						disabled={loading}
						class="w-full min-h-11 px-4 bg-brand text-white rounded-lg hover:bg-brand-hover disabled:opacity-50 disabled:cursor-not-allowed flex items-center justify-center gap-2"
					>
						{#if loading}
							<LoaderCircle size={18} class="animate-spin" />
						{/if}
						Send reset link
					</button>
				</form>

				<p class="mt-6 text-center text-sm text-gray-600 dark:text-gray-400">
					Remember your password?
					<a
						href={resolve('auth/login')}
						class="text-brand dark:text-brand-muted hover:text-brand dark:hover:text-brand-muted font-medium"
					>
						Sign in
					</a>
				</p>
			{/if}
		</div>
	</div>
</div>
