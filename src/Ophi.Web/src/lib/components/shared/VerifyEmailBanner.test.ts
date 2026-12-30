import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/svelte';
import VerifyEmailBanner from './VerifyEmailBanner.svelte';
import { api } from '#lib/api/client.ts';

vi.mock('#lib/api/client.ts', async () => {
	const actual = await vi.importActual('#lib/api/client.ts');
	return { ...actual, api: { resendEmailVerification: vi.fn() } };
});

describe('VerifyEmailBanner', () => {
	it('should send the link again when asked', async () => {
		vi.mocked(api.resendEmailVerification).mockResolvedValue(undefined);
		render(VerifyEmailBanner, { props: { email: 'me@example.com' } });
		expect(screen.getByRole('status')).toHaveTextContent('the link sent to me@example.com');

		await fireEvent.click(screen.getByRole('button', { name: 'Send it again' }));

		expect(await screen.findByText(/A new link is on its way/)).toBeInTheDocument();
		expect(screen.queryByRole('button')).not.toBeInTheDocument();
	});
});
