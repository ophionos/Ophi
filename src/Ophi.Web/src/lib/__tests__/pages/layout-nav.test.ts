import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent, within, waitFor } from '@testing-library/svelte';
import Layout from '../../../routes/+layout.svelte';
import { page } from '$app/state';
import { goto, invalidateAll } from '$app/navigation';
import { api, ApiError } from '#lib/api/client.ts';

vi.mock('#lib/stores/liveUpdates.svelte.ts', () => ({
	liveUpdates: { connect: vi.fn(), disconnect: vi.fn(), subscribe: vi.fn(() => () => {}) }
}));

vi.mock('#lib/stores/fx.svelte.ts', () => ({
	fx: { load: vi.fn(), reset: vi.fn() }
}));

const data = {
	user: { id: 'u1', email: 'user@example.com', name: 'User' },
	authChecked: true,
	isPublic: false
};

function renderAt(path: string) {
	page.url = new URL(`http://localhost${path}`) as unknown as typeof page.url;
	render(Layout, { props: { data } });
	return screen.getByRole('navigation', { name: 'Main navigation' });
}

describe('main navigation', () => {
	beforeEach(() => {
		vi.clearAllMocks();
	});

	it('should list Tags, Stores and Scrape Health in the Manage menu when it is opened', async () => {
		const nav = renderAt('/dashboard');

		await fireEvent.click(within(nav).getByRole('button', { name: 'Manage' }));

		const menu = nav.querySelector('[data-manage-menu]') as HTMLElement;
		const links = within(menu).getAllByRole('link');
		expect(links.map((l) => l.textContent?.trim())).toEqual(['Tags', 'Stores', 'Scrape Health']);
		expect(links.map((l) => l.getAttribute('href'))).toEqual(['/tags', '/stores', '/scrape-health']);
	});

	it('should link Settings straight to the settings page when on the desktop nav', () => {
		const nav = renderAt('/dashboard');

		const settings = within(nav).getByRole('link', { name: 'Settings' });
		expect(settings).toHaveAttribute('href', '/settings');
		expect(within(nav).queryByText('App Settings')).not.toBeInTheDocument();
	});

	it('should highlight Manage and not Settings when on a library page', () => {
		const nav = renderAt('/stores');

		expect(within(nav).getByRole('button', { name: 'Manage' }).className).toContain('bg-brand-light');
		expect(within(nav).getByRole('link', { name: 'Settings' })).not.toHaveAttribute('aria-current');
	});

	it('should mark Settings as the current page when on a settings tab', () => {
		const nav = renderAt('/settings/scraping');

		expect(within(nav).getByRole('link', { name: 'Settings' })).toHaveAttribute('aria-current', 'page');
		expect(within(nav).getByRole('button', { name: 'Manage' }).className).not.toContain('bg-brand-light');
	});

	it('should group the library pages under Manage and keep Settings separate when on the mobile menu', async () => {
		const nav = renderAt('/dashboard');

		await fireEvent.click(within(nav).getByRole('button', { name: 'Toggle menu' }));

		const mobile = nav.querySelector('[data-mobile-menu]') as HTMLElement;
		const group = within(mobile).getByRole('group', { name: 'Manage' });
		expect(within(group).getAllByRole('link').map((l) => l.textContent?.trim())).toEqual([
			'Tags',
			'Stores',
			'Scrape Health'
		]);
		expect(within(mobile).getByRole('link', { name: 'Settings' })).toHaveAttribute('href', '/settings');
		expect(within(mobile).queryByText('App Settings')).not.toBeInTheDocument();
	});

	it('should link Baskets next to Comparisons in the desktop nav', () => {
		const nav = renderAt('/dashboard');

		expect(within(nav).getByRole('link', { name: 'Baskets' })).toHaveAttribute('href', '/baskets');
	});

	it('should mark Baskets as the current page when on a basket page', () => {
		const nav = renderAt('/baskets/b1');

		expect(within(nav).getByRole('link', { name: 'Baskets' })).toHaveAttribute('aria-current', 'page');
	});
});

describe('failed session check', () => {
	const signedOut = { user: null, authChecked: false, isPublic: false };
	const user = data.user;

	beforeEach(() => {
		vi.clearAllMocks();
		vi.restoreAllMocks();
		page.url = new URL('http://localhost/dashboard') as unknown as typeof page.url;
	});

	it('should reload the page data when the retried check succeeds', async () => {
		vi.spyOn(api, 'me').mockResolvedValue(user);

		render(Layout, { props: { data: signedOut } });

		await waitFor(() => expect(invalidateAll).toHaveBeenCalledTimes(1));
		expect(goto).not.toHaveBeenCalled();
	});

	it('should redirect to login when the check answers 401', async () => {
		vi.spyOn(api, 'me').mockRejectedValue(new ApiError('Unauthorized', 'No', undefined, 401));

		render(Layout, { props: { data: signedOut } });

		await waitFor(() => expect(goto).toHaveBeenCalledWith('/auth/login'));
		expect(invalidateAll).not.toHaveBeenCalled();
	});

	it.each([
		['a 502', new ApiError('UnknownError', 'Bad gateway', undefined, 502)],
		['a 429', new ApiError('TooManyRequests', 'Slow down', undefined, 429)],
		['a network failure', new TypeError('Failed to fetch')]
	])('should offer a retry instead of the login page on %s', async (_name, failure) => {
		const me = vi.spyOn(api, 'me').mockRejectedValue(failure);

		render(Layout, { props: { data: signedOut } });

		expect(await screen.findByText('Could not reach the server')).toBeInTheDocument();
		expect(goto).not.toHaveBeenCalled();
		me.mockResolvedValue(user);
		await fireEvent.click(screen.getByRole('button', { name: 'Retry' }));
		await waitFor(() => expect(invalidateAll).toHaveBeenCalledTimes(1));
	});

	it('should show the retry state, not loop, when the reload still has no user', async () => {
		const me = vi.spyOn(api, 'me').mockResolvedValue(user);

		const { rerender } = render(Layout, { props: { data: signedOut } });
		vi.mocked(invalidateAll).mockImplementationOnce(async () => {
			await rerender({ data: { ...signedOut } });
		});

		expect(await screen.findByText('Could not reach the server')).toBeInTheDocument();
		expect(me).toHaveBeenCalledTimes(1);
		expect(invalidateAll).toHaveBeenCalledTimes(1);
	});
});
