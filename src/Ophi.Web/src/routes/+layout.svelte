<script lang="ts">
	import '../app.css';
	import { onMount, untrack } from 'svelte';
	import { LoaderCircle, LogOut, Menu, X, ChevronDown, Tag, Store, Search, Activity, SlidersHorizontal, UserRound } from 'lucide-svelte';
	import OphiLogo from '#lib/components/shared/OphiLogo.svelte';
	import { auth } from '#lib/stores/auth.svelte.ts';
	import { theme } from '#lib/stores/theme.svelte.ts';
	import { api, ApiError, type SessionUser } from '#lib/api/client.ts';
	import { goto, invalidateAll, onNavigate } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { page, navigating } from '$app/state';
	import ThemeToggle from '#lib/components/shared/ThemeToggle.svelte';
	import NotificationBell from '#lib/components/shared/NotificationBell.svelte';
	import CommandPalette from '#lib/components/shared/CommandPalette.svelte';
	import Toaster from '#lib/components/shared/Toaster.svelte';
	import { toast } from '#lib/stores/toast.svelte.ts';
	import { notifications } from '#lib/stores/notifications.svelte.ts';
	import { liveUpdates } from '#lib/stores/liveUpdates.svelte.ts';
	import { session } from '#lib/stores/session.svelte.ts';
	import { tags } from '#lib/stores/tags.svelte.ts';
	import SkipLink from '#lib/components/shared/SkipLink.svelte';
	import OfflineBanner from '#lib/components/shared/OfflineBanner.svelte';
	import StalledChecksBanner from '#lib/components/shared/StalledChecksBanner.svelte';
	import VerifyEmailBanner from '#lib/components/shared/VerifyEmailBanner.svelte';
	import { menuKeyNav } from '#lib/actions/menuKeyNav.ts';
	import InstallPrompt from '#lib/components/shared/InstallPrompt.svelte';
	import NavigationProgress from '#lib/components/shared/NavigationProgress.svelte';
	import { fx } from '#lib/stores/fx.svelte.ts';
	import { isApplePlatform, shortcutHint } from '#lib/utils/shortcut.ts';

	interface Props {
		children?: import('svelte').Snippet;
		data: {
			user: SessionUser | null;
			authChecked: boolean;
			isPublic: boolean;
		};
	}

	let props: Props = $props();
	const data = $derived(props.data);
	const children = $derived(props.children);
	let mobileMenuOpen = $state(false);
	let sessionCheck = $state<'checking' | 'unreachable' | 'limited'>('checking');
	let sessionCheckRunning = false;
	let manageOpen = $state(false);
	let userMenuOpen = $state(false);
	let commandPaletteOpen = $state(false);

	const currentPath = $derived(page.url.pathname);

	function isActive(resolved: string): boolean {
		if (resolved === resolve('dashboard')) return currentPath === resolved || currentPath === resolve('/');
		return currentPath.startsWith(resolved);
	}

	const manageActive = $derived(
		isActive(resolve('tags')) || isActive(resolve('stores')) || isActive(resolve('scrape-health'))
	);

	function navLinkClass(resolved: string): string {
		return isActive(resolved)
			? 'text-brand dark:text-brand-muted bg-brand-light dark:bg-brand-dark/30'
			: 'text-gray-700 dark:text-gray-300 hover:text-brand dark:hover:text-brand-muted hover:bg-surface-2';
	}

	const shouldCheckAuth = $derived(!data.isPublic && !data.authChecked);

	// Back to where the user is now. After a shallow replaceState that is page.shallow's URL.
	function loginHref(): string {
		const url = page.shallow?.url ?? page.url;
		return `${resolve('auth/login')}?returnTo=${encodeURIComponent(url.pathname + url.search)}`;
	}

	$effect(() => {
		if (data.isPublic) session.reset();
	});

	function getUserInitial(): string {
		if (!data.user?.name) return '?';
		return data.user.name.charAt(0).toUpperCase();
	}

	function handleClickOutside(e: MouseEvent) {
		const target = e.target as HTMLElement;
		if (!target.closest('[data-manage-menu]')) {
			manageOpen = false;
		}
		if (!target.closest('[data-user-menu]')) {
			userMenuOpen = false;
		}
	}

	function handleKeydown(e: KeyboardEvent) {
		if (e.key === 'Escape') {
			manageOpen = false;
			userMenuOpen = false;
		}
		if (e.key === 'k' && (e.metaKey || e.ctrlKey)) {
			e.preventDefault();
			commandPaletteOpen = !commandPaletteOpen;
		}
	}

	onNavigate((navigation) => {
		if (!document.startViewTransition) return;

		return new Promise((resolve) => {
			document.startViewTransition(async () => {
				resolve();
				await navigation.complete;
			});
		});
	});

	// SSR has no navigator, so the hint starts as Ctrl+K and switches to ⌘K on Apple platforms.
	let paletteHint = $state(shortcutHint('K', false));

	onMount(() => {
		paletteHint = shortcutHint('K', isApplePlatform(navigator));

		// Hydration marker for Playwright: fills/clicks that land before hydration hit the
		// native form/anchor behavior instead of the JS handlers. `networkidle` can't serve
		// as the wait — the app-wide SSE connection keeps the network permanently busy.
		document.body.dataset.hydrated = 'true';

		// Initialize theme
		theme.init();

		document.addEventListener('click', handleClickOutside);
		document.addEventListener('keydown', handleKeydown);

		return () => {
			document.removeEventListener('click', handleClickOutside);
			document.removeEventListener('keydown', handleKeydown);
		};
	});

	// The layout load could not say who is signed in. Ask again, and when that works reload every
	// loader so `data.user` and the page data arrive. Only a 401 means signed out. One attempt per
	// failed load: a reload that still has no user ends in the retry state, not in another reload.
	async function checkSession() {
		if (sessionCheckRunning) return;
		sessionCheckRunning = true;
		sessionCheck = 'checking';
		try {
			auth.setUser(await api.me());
			await invalidateAll();
			if (shouldCheckAuth) sessionCheck = 'unreachable';
		} catch (error) {
			const status = error instanceof ApiError ? error.status : 0;
			if (status === 401) goto(loginHref());
			else sessionCheck = status === 429 ? 'limited' : 'unreachable';
		} finally {
			sessionCheckRunning = false;
		}
	}

	$effect(() => {
		if (shouldCheckAuth) untrack(checkSession);
	});

	$effect(() => {
		auth.setUser(data.user);
	});

	// One app-wide SSE connection while signed in; surfaces subscribe via the liveUpdates store.
	$effect(() => {
		if (data.user) {
			liveUpdates.connect();
			fx.load(data.user.id);
		} else {
			liveUpdates.disconnect();
		}
	});

	/** Drops what belongs to the signed-in account, so the next one does not see it. */
	function clearAccountState() {
		auth.logout();
		liveUpdates.disconnect();
		fx.reset();
		notifications.clear();
		tags.clear();
	}

	async function handleLogout() {
		try {
			await api.logout();
		} catch (error) {
			// 401: the session is gone already, which is what logout is for.
			if (!(error instanceof ApiError && error.status === 401)) {
				console.error('Logout failed:', error);
				toast.error('Could not log out. Try again.');
				return;
			}
		}
		clearAccountState();
		session.reset();
		goto(resolve('auth/login'));
	}
</script>

<svelte:head>
	<title>Ophi - Price Tracker</title>
</svelte:head>

<SkipLink />
<NavigationProgress active={navigating.to !== null} />
<div class="min-h-screen bg-surface-0 transition-colors">
	{#if data.user}
		<nav class="sticky top-0 z-50 bg-surface-1/80 backdrop-blur-md border-b border-gray-200 dark:border-gray-700" aria-label="Main navigation">
			<div class="max-w-7xl mx-auto px-4 sm:px-6 lg:px-8">
				<div class="flex justify-between h-14">
					<div class="flex items-center">
						<!-- Mobile menu button -->
						<button
							onclick={() => (mobileMenuOpen = !mobileMenuOpen)}
							class="md:hidden flex min-h-11 min-w-11 items-center justify-center -ml-2 mr-1 text-gray-500 dark:text-gray-400 hover:text-gray-700 dark:hover:text-gray-200 hover:bg-gray-100 dark:hover:bg-gray-700 rounded-md"
							aria-label="Toggle menu"
							aria-expanded={mobileMenuOpen}
						>
							{#if mobileMenuOpen}
								<X size={24} />
							{:else}
								<Menu size={24} />
							{/if}
						</button>
						<a
							href={resolve('dashboard')}
							aria-label="Ophi dashboard"
							class="flex min-h-11 min-w-11 items-center justify-center gap-2 text-lg font-bold tracking-tight text-gray-900 dark:text-white"
						>
							<OphiLogo size={28} class="rounded" />
							<span class="hidden xl:inline" aria-hidden="true">Ophi</span>
						</a>
						<div class="hidden md:flex ml-3 lg:ml-8 space-x-1">
							<a
								href={resolve('dashboard')}
								class="px-2.5 lg:px-3 py-1.5 text-sm font-medium {navLinkClass(resolve('dashboard'))} rounded-md transition-colors"
								aria-current={isActive(resolve('dashboard')) ? 'page' : undefined}
							>
								Dashboard
							</a>
							<a
								href={resolve('comparisons')}
								class="px-2.5 lg:px-3 py-1.5 text-sm font-medium {navLinkClass(resolve('comparisons'))} rounded-md transition-colors"
								aria-current={isActive(resolve('comparisons')) ? 'page' : undefined}
							>
								Comparisons
							</a>
							<a
								href={resolve('baskets')}
								class="px-2.5 lg:px-3 py-1.5 text-sm font-medium {navLinkClass(resolve('baskets'))} rounded-md transition-colors"
								aria-current={isActive(resolve('baskets')) ? 'page' : undefined}
							>
								Baskets
							</a>
							<a
								href={resolve('alerts')}
								class="px-2.5 lg:px-3 py-1.5 text-sm font-medium {navLinkClass(resolve('alerts'))} rounded-md transition-colors"
								aria-current={isActive(resolve('alerts')) ? 'page' : undefined}
							>
								Alerts
							</a>
							<!-- Manage dropdown: the library pages. Settings is a plain link to its own tabs. -->
							<div class="relative" data-manage-menu use:menuKeyNav>
								<button
									onclick={() => (manageOpen = !manageOpen)}
									class="px-2.5 lg:px-3 py-1.5 text-sm font-medium {manageActive ? 'text-brand dark:text-brand-muted bg-brand-light dark:bg-brand-dark/30' : 'text-gray-700 dark:text-gray-300 hover:text-brand dark:hover:text-brand-muted hover:bg-surface-2'} rounded-md transition-colors flex items-center gap-1"
									aria-expanded={manageOpen}
									aria-haspopup="true"
								>
									Manage
									<ChevronDown size={12} class="transition-transform {manageOpen ? 'rotate-180' : ''}" />
								</button>
								{#if manageOpen}
									<div class="absolute left-0 mt-1 w-48 bg-surface-1 rounded-lg shadow-lg border border-gray-200 dark:border-gray-700 py-1 z-50">
										<a
											href={resolve('tags')}
											onclick={() => (manageOpen = false)}
											class="flex items-center gap-2.5 px-3 py-2 text-sm text-gray-700 dark:text-gray-300 hover:bg-surface-2 hover:text-brand dark:hover:text-brand-muted transition-colors"
										>
											<Tag size={15} class="text-gray-400 dark:text-gray-500" />
											Tags
										</a>
										<a
											href={resolve('stores')}
											onclick={() => (manageOpen = false)}
											class="flex items-center gap-2.5 px-3 py-2 text-sm text-gray-700 dark:text-gray-300 hover:bg-surface-2 hover:text-brand dark:hover:text-brand-muted transition-colors"
										>
											<Store size={15} class="text-gray-400 dark:text-gray-500" />
											Stores
										</a>
										<a
											href={resolve('scrape-health')}
											onclick={() => (manageOpen = false)}
											class="flex items-center gap-2.5 px-3 py-2 text-sm text-gray-700 dark:text-gray-300 hover:bg-surface-2 hover:text-brand dark:hover:text-brand-muted transition-colors"
										>
											<Activity size={15} class="text-gray-400 dark:text-gray-500" />
											Scrape Health
										</a>
									</div>
								{/if}
							</div>
							<a
								href={resolve('settings')}
								class="px-2.5 lg:px-3 py-1.5 text-sm font-medium {navLinkClass(resolve('settings'))} rounded-md transition-colors"
								aria-current={isActive(resolve('settings')) ? 'page' : undefined}
							>
								Settings
							</a>
						</div>
					</div>
					<div class="flex items-center gap-1 lg:gap-3">
						<button
							onclick={() => (commandPaletteOpen = true)}
							class="tap-area hidden md:flex h-9 w-9 lg:w-auto xl:w-56 items-center justify-center lg:justify-start gap-2 lg:px-3 text-sm text-gray-500 dark:text-gray-400 bg-surface-2 rounded-md hover:bg-surface-3 hover:text-gray-700 dark:hover:text-gray-200 transition-colors"
							aria-label="Open command palette"
							data-command-palette-trigger
						>
							<Search size={15} />
							<span class="hidden lg:inline">Search</span>
							<kbd class="hidden lg:inline ml-auto pl-2 font-sans text-xs font-medium text-gray-400 dark:text-gray-500">{paletteHint}</kbd>
						</button>
						<ThemeToggle />
						<NotificationBell />
						<!-- User menu dropdown -->
						<div class="relative hidden md:block" data-user-menu use:menuKeyNav>
							<button
								onclick={() => (userMenuOpen = !userMenuOpen)}
								class="flex items-center gap-2 p-1 rounded-full hover:bg-surface-2 transition-colors"
								aria-label="User menu"
								aria-expanded={userMenuOpen}
								aria-haspopup="true"
							>
								<div class="w-7 h-7 rounded-full bg-brand text-white text-xs font-semibold flex items-center justify-center">
									{getUserInitial()}
								</div>
								<ChevronDown size={12} class="text-gray-500 dark:text-gray-400 transition-transform {userMenuOpen ? 'rotate-180' : ''}" />
							</button>
							{#if userMenuOpen}
								<div class="absolute right-0 mt-1 w-48 bg-surface-1 rounded-lg shadow-lg border border-gray-200 dark:border-gray-700 py-1 z-50">
									<div class="px-4 py-2 border-b border-gray-200 dark:border-gray-700">
										<p class="text-sm font-medium text-gray-900 dark:text-white truncate">{data.user.name}</p>
										<p class="text-xs text-gray-500 dark:text-gray-400 truncate">{data.user.email}</p>
									</div>
									<a
										href={resolve('settings/account')}
										onclick={() => (userMenuOpen = false)}
										class="flex items-center gap-2 px-4 py-2 text-sm text-gray-700 dark:text-gray-300 hover:bg-surface-2 hover:text-brand dark:hover:text-brand-muted transition-colors"
									>
										<UserRound size={14} />
										Account
									</a>
									<button
										onclick={() => { userMenuOpen = false; handleLogout(); }}
										class="w-full text-left px-4 py-2 text-sm text-danger hover:bg-surface-2 transition-colors flex items-center gap-2"
									>
										<LogOut size={14} />
										Logout
									</button>
								</div>
							{/if}
						</div>
					</div>
				</div>
			</div>

			<!-- Mobile menu -->
			{#if mobileMenuOpen}
				<div class="md:hidden border-t border-gray-200 dark:border-gray-700" data-mobile-menu>
					<div class="px-4 py-3 space-y-1">
						<a
							href={resolve('dashboard')}
							onclick={() => (mobileMenuOpen = false)}
							class="flex min-h-11 items-center px-3 text-base font-medium {navLinkClass(resolve('dashboard'))} rounded-md"
							aria-current={isActive(resolve('dashboard')) ? 'page' : undefined}
						>
							Dashboard
						</a>
						<a
							href={resolve('comparisons')}
							onclick={() => (mobileMenuOpen = false)}
							class="flex min-h-11 items-center px-3 text-base font-medium {navLinkClass(resolve('comparisons'))} rounded-md"
							aria-current={isActive(resolve('comparisons')) ? 'page' : undefined}
						>
							Comparisons
						</a>
						<a
							href={resolve('baskets')}
							onclick={() => (mobileMenuOpen = false)}
							class="flex min-h-11 items-center px-3 text-base font-medium {navLinkClass(resolve('baskets'))} rounded-md"
							aria-current={isActive(resolve('baskets')) ? 'page' : undefined}
						>
							Baskets
						</a>
						<a
							href={resolve('alerts')}
							onclick={() => (mobileMenuOpen = false)}
							class="flex min-h-11 items-center px-3 text-base font-medium {navLinkClass(resolve('alerts'))} rounded-md"
							aria-current={isActive(resolve('alerts')) ? 'page' : undefined}
						>
							Alerts
						</a>
						<div role="group" aria-labelledby="mobile-manage-heading" class="pt-2 mt-2 space-y-1 border-t border-gray-200 dark:border-gray-700">
							<p id="mobile-manage-heading" class="px-3 py-1 text-xs font-semibold text-gray-400 dark:text-gray-500 uppercase tracking-wider">Manage</p>
							<a
								href={resolve('tags')}
								onclick={() => (mobileMenuOpen = false)}
								class="flex min-h-11 items-center gap-2.5 px-3 text-base font-medium {navLinkClass(resolve('tags'))} rounded-md"
								aria-current={isActive(resolve('tags')) ? 'page' : undefined}
							>
								<Tag size={18} class="text-gray-400 dark:text-gray-500" />
								Tags
							</a>
							<a
								href={resolve('stores')}
								onclick={() => (mobileMenuOpen = false)}
								class="flex min-h-11 items-center gap-2.5 px-3 text-base font-medium {navLinkClass(resolve('stores'))} rounded-md"
								aria-current={isActive(resolve('stores')) ? 'page' : undefined}
							>
								<Store size={18} class="text-gray-400 dark:text-gray-500" />
								Stores
							</a>
							<a
								href={resolve('scrape-health')}
								onclick={() => (mobileMenuOpen = false)}
								class="flex min-h-11 items-center gap-2.5 px-3 text-base font-medium {navLinkClass(resolve('scrape-health'))} rounded-md"
								aria-current={isActive(resolve('scrape-health')) ? 'page' : undefined}
							>
								<Activity size={18} class="text-gray-400 dark:text-gray-500" />
								Scrape Health
							</a>
						</div>
						<div class="pt-2 mt-2 border-t border-gray-200 dark:border-gray-700">
							<a
								href={resolve('settings')}
								onclick={() => (mobileMenuOpen = false)}
								class="flex min-h-11 items-center gap-2.5 px-3 text-base font-medium {navLinkClass(resolve('settings'))} rounded-md"
								aria-current={isActive(resolve('settings')) ? 'page' : undefined}
							>
								<SlidersHorizontal size={18} class="text-gray-400 dark:text-gray-500" />
								Settings
							</a>
						</div>
					</div>
					<div class="border-t border-gray-200 dark:border-gray-700 px-4 py-3">
						<div class="flex items-center justify-between">
							<div class="flex items-center gap-3">
								<div class="w-8 h-8 rounded-full bg-brand text-white text-sm font-semibold flex items-center justify-center">
									{getUserInitial()}
								</div>
								<span class="text-sm font-medium text-gray-700 dark:text-gray-300"
									>{data.user.name}</span
								>
							</div>
							<button
								onclick={() => {
									mobileMenuOpen = false;
									handleLogout();
								}}
								class="flex min-h-11 items-center gap-2 px-3 text-sm font-medium text-danger hover:bg-danger/10 rounded-md"
							>
								<LogOut size={18} />
								Logout
							</button>
						</div>
					</div>
				</div>
			{/if}
		</nav>
	{/if}

	{#if data.user}
		<CommandPalette isOpen={commandPaletteOpen} onClose={() => (commandPaletteOpen = false)} />
	{/if}

	<Toaster />
	{#if data.user}
		<!-- Signed-in only: asking a first-time visitor to install the app before they have an
		     account put the banner over the marketing page, register and login. -->
		<InstallPrompt />
	{/if}

	{#if data.user}
		<OfflineBanner />
		{#if data.user.checksStalledSince}
			<StalledChecksBanner since={data.user.checksStalledSince} />
		{/if}
		{#if data.user.emailUnverified}
			<VerifyEmailBanner email={data.user.email} />
		{/if}
	{/if}

	{#if session.expired && !data.isPublic}
		<div
			role="alert"
			class="sticky top-14 z-40 flex flex-wrap items-center justify-center gap-x-3 bg-warning/10 border-b border-warning/30 px-4 text-sm text-warning"
		>
			Session expired.
			<a href={loginHref()} onclick={clearAccountState} class="inline-flex min-h-11 items-center font-semibold underline">
				Sign in again
			</a>
		</div>
	{/if}

	{#if shouldCheckAuth && sessionCheck !== 'checking'}
		<main id="main-content" class="flex flex-col items-center justify-center gap-4 min-h-screen px-4 text-center">
			<p role="alert" class="text-sm text-gray-600 dark:text-gray-300">
				{sessionCheck === 'limited' ? 'Too many requests, try again in a moment' : 'Could not reach the server'}
			</p>
			<button
				onclick={checkSession}
				class="min-h-11 px-4 text-sm font-medium text-white bg-brand rounded-md hover:bg-brand-hover"
			>
				Retry
			</button>
		</main>
	{:else if shouldCheckAuth}
		<div class="flex items-center justify-center min-h-screen">
			<LoaderCircle size={32} class="animate-spin text-gray-400" />
		</div>
	{:else}
		<main id="main-content" class={data.user ? 'max-w-7xl mx-auto px-4 sm:px-6 lg:px-8 py-6' : ''}>
			{@render children?.()}
		</main>
	{/if}
</div>
