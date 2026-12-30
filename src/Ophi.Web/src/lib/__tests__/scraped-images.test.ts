// @vitest-environment node
import { describe, it, expect } from 'vitest';
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';

const src = join(import.meta.dirname, '../..');

describe('scraped images', () => {
	// A store's image host must not learn the address of this install. The challenge view is left
	// out: its image is a data: URL, which sends no request.
	it('should send no referrer from any image with a remote address', () => {
		const tags = (readdirSync(src, { recursive: true }) as string[])
			.filter((file) => file.endsWith('.svelte') && !file.endsWith('ChallengeModal.svelte'))
			.flatMap((file) =>
				(readFileSync(join(src, file), 'utf8').match(/<img\b[\s\S]*?\/>/g) ?? []).map((tag) => ({
					file,
					tag
				}))
			);

		expect(tags.length).toBeGreaterThanOrEqual(8);
		expect(tags.filter((t) => !t.tag.includes('referrerpolicy="no-referrer"')).map((t) => t.file)).toEqual([]);
	});
});
