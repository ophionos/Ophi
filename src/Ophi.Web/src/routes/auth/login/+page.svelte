<script lang="ts">
	import { goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { page } from '$app/state';
	import { api, ApiError } from '#lib/api/client.ts';
	import { auth } from '#lib/stores/auth.svelte.ts';
	import { toast } from '#lib/stores/toast.svelte.ts';
	import { session } from '#lib/stores/session.svelte.ts';
	import { safeReturnTo } from '#lib/utils/returnTo.ts';
	import { LoaderCircle, Eye, EyeOff } from 'lucide-svelte';
	import OphiLogo from '#lib/components/shared/OphiLogo.svelte';
	import ThemeToggle from '#lib/components/shared/ThemeToggle.svelte';
	import FormError from '#lib/components/shared/FormError.svelte';
	import type { PageData } from './$types';

	// Optional so the page also renders standalone (component tests); SvelteKit always passes it.
	let { data }: { data?: PageData } = $props();
	const registrationOpen = $derived(data?.registrationOpen ?? true);

	let email = $state('');
	let password = $state('');
	let showPassword = $state(false);
	let error = $state('');
	let fieldErrors = $state<Record<string, string[]>>({});
	let loading = $state(false);

	function getFieldError(field: string): string[] {
		return fieldErrors[field] ?? [];
	}

	/** In Production the session cookie is `Secure`: over plain HTTP the browser drops it silently. */
	async function sessionKept(): Promise<boolean> {
		try {
			await api.me();
			return true;
		} catch (err) {
			return !(err instanceof ApiError && err.status === 401);
		}
	}

	async function handleSubmit(e: Event) {
		e.preventDefault();
		loading = true;
		error = '';
		fieldErrors = {};

		try {
			const user = await api.login(email, password);
			if (window.isSecureContext === false && !(await sessionKept())) {
				error =
					'Your browser refused the session cookie, because this page is not on HTTPS. Open Ophi over HTTPS, or ask the operator to set APP_URL to this address.';
				return;
			}
			auth.login(user);
			session.reset();
			toast.success('Welcome back!');
			goto(safeReturnTo(page.url.searchParams.get('returnTo')) ?? resolve('dashboard'));
		} catch (err) {
			if (err instanceof ApiError && err.hasFieldErrors()) {
				fieldErrors = err.details;
				error = '';
			} else {
				error = err instanceof Error ? err.message : 'Login failed';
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
				Sign in to your account
			</h2>
		</div>

		<div class="bg-surface-1 border border-gray-200 dark:border-gray-700 py-8 px-6 rounded-xl">
			<form onsubmit={handleSubmit} class="space-y-6">
				{#if error}
					<FormError variant="box" message={error} />
				{/if}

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
						aria-invalid={getFieldError('email').length > 0}
						aria-describedby={getFieldError('email').length > 0 ? 'email-errors' : undefined}
						class="w-full px-3 min-h-11 border rounded-lg bg-surface-field text-gray-900 dark:text-white focus:ring-2 focus:ring-brand focus:border-transparent {getFieldError(
							'email'
						).length > 0
							? 'border-danger bg-danger/10'
							: 'border-gray-300 dark:border-gray-600'}"
					/>
					{#if getFieldError('email').length > 0}
						<div role="alert">
							<ul id="email-errors" class="mt-1 text-xs text-danger">
								{#each getFieldError('email') as err, i (i)}
									<li>{err}</li>
								{/each}
							</ul>
						</div>
					{/if}
				</div>

				<div>
					<label
						for="password"
						class="block text-sm font-medium text-gray-700 dark:text-gray-300 mb-1"
					>
						Password
					</label>
					<div class="relative">
						<input
							type={showPassword ? 'text' : 'password'}
							id="password"
							value={password}
							oninput={(e) => (password = e.currentTarget.value)}
							required
							aria-invalid={getFieldError('password').length > 0}
							aria-describedby={getFieldError('password').length > 0
								? 'password-errors'
								: undefined}
							class="w-full px-3 min-h-11 pr-12 border rounded-lg bg-surface-field text-gray-900 dark:text-white focus:ring-2 focus:ring-brand focus:border-transparent {getFieldError(
								'password'
							).length > 0
								? 'border-danger bg-danger/10'
								: 'border-gray-300 dark:border-gray-600'}"
						/>
						<button
							type="button"
							onclick={() => (showPassword = !showPassword)}
							class="absolute inset-y-0 right-0 flex min-w-11 items-center justify-center text-gray-400 hover:text-gray-600 dark:hover:text-gray-300"
							aria-label={showPassword ? 'Hide password' : 'Show password'}
							data-testid="toggle-password"
						>
							{#if showPassword}
								<EyeOff size={16} />
							{:else}
								<Eye size={16} />
							{/if}
						</button>
					</div>
					{#if getFieldError('password').length > 0}
						<div role="alert">
							<ul id="password-errors" class="mt-1 text-xs text-danger">
								{#each getFieldError('password') as err, i (i)}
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
					Sign in
				</button>
			</form>

			<p class="mt-4 text-center text-sm text-gray-600 dark:text-gray-400">
				<a
					href={resolve('auth/forgot-password')}
					class="text-brand dark:text-brand-muted hover:text-brand dark:hover:text-brand-muted font-medium"
				>
					Forgot your password?
				</a>
			</p>

			{#if registrationOpen}
				<p class="mt-2 text-center text-sm text-gray-600 dark:text-gray-400">
					Don't have an account?
					<a
						href={resolve('auth/register')}
						class="text-brand dark:text-brand-muted hover:text-brand dark:hover:text-brand-muted font-medium"
					>
						Sign up
					</a>
				</p>
			{/if}
		</div>
	</div>
</div>
