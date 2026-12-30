import { describe, it, expect } from 'vitest';
import { render, screen } from '@testing-library/svelte';
import StalledChecksBanner from './StalledChecksBanner.svelte';
import { formatDateTime } from '#lib/format.ts';

describe('StalledChecksBanner', () => {
	it('should say since when no check has run', () => {
		const since = '2026-01-02T10:00:00Z';
		render(StalledChecksBanner, { props: { since } });

		expect(screen.getByRole('status')).toHaveTextContent(`No price checks since ${formatDateTime(since)}.`);
	});
});
