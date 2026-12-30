import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/svelte';
import Layout from '../../../routes/+layout.svelte';
import { page } from '$app/state';
import { goto } from '$app/navigation';
import { api, ApiError } from '#lib/api/client.ts';
import { session } from '#lib/stores/session.svelte.ts';
import { toast } from '#lib/stores/toast.svelte.ts';

vi.mock('#lib/stores/liveUpdates.svelte.ts', () => ({
	liveUpdates: { connect: vi.fn(), disconnect: vi.fn(), subscribe: vi.fn(() => () => {}) }
}));
vi.mock('#lib/stores/fx.svelte.ts', () => ({ fx: { load: vi.fn(), reset: vi.fn() } }));

const signedIn = { user: { id: 'u1', email: 'a@b.co', name: 'A' }, authChecked: true, isPublic: false };
const unchecked = { user: null, authChecked: false, isPublic: false };

function renderAt(path: string, data: typeof signedIn | typeof unchecked = signedIn) {
	page.url = new URL(`http://localhost${path}`) as unknown as typeof page.url;
	render(Layout, { props: { data } });
}

async function signOut() {
	await fireEvent.click(screen.getByRole('button', { name: 'User menu' }));
	await fireEvent.click(screen.getByRole('button', { name: 'Logout' }));
}

describe('session handling in the layout', () => {
	beforeEach(() => {
		vi.restoreAllMocks();
		session.reset();
		vi.spyOn(api, 'getNotificationCount').mockResolvedValue({ unread: 0 });
	});

	it('should say the session expired and link to login with the way back', async () => {
		renderAt('/products/p1?days=30');
		session.expire();

		const link = await screen.findByRole('link', { name: /sign in again/i });

		expect(screen.getByRole('alert')).toHaveTextContent('Session expired');
		expect(link).toHaveAttribute('href', '/auth/login?returnTo=%2Fproducts%2Fp1%3Fdays%3D30');
	});

	it('should send a signed-out visitor to login with the way back', async () => {
		vi.spyOn(api, 'me').mockRejectedValue(new ApiError('Unauthorized', 'no', undefined, 401));

		renderAt('/tags', unchecked);

		await waitFor(() => expect(goto).toHaveBeenCalledWith('/auth/login?returnTo=%2Ftags'));
	});

	it('should say to wait when the session check is rate limited', async () => {
		vi.spyOn(api, 'me').mockRejectedValue(new ApiError('TooManyRequests', 'slow down', undefined, 429));

		renderAt('/tags', unchecked);

		expect(await screen.findByRole('alert')).toHaveTextContent('Too many requests, try again in a moment');
		expect(screen.queryByText('Could not reach the server')).not.toBeInTheDocument();
	});

	it('should treat a 401 on logout as signed out', async () => {
		vi.spyOn(api, 'logout').mockRejectedValue(new ApiError('Unauthorized', 'no', undefined, 401));
		renderAt('/dashboard');

		await signOut();

		await waitFor(() => expect(goto).toHaveBeenCalledWith('/auth/login'));
	});

	it('should show a toast and stay when logout fails', async () => {
		const error = vi.spyOn(toast, 'error');
		vi.spyOn(api, 'logout').mockRejectedValue(new ApiError('BadGateway', 'down', undefined, 502));
		vi.spyOn(console, 'error').mockImplementation(() => {});
		renderAt('/dashboard');

		await signOut();

		await waitFor(() => expect(error).toHaveBeenCalled());
		expect(goto).not.toHaveBeenCalled();
	});
});
