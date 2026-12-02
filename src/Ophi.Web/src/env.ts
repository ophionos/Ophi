import { defineEnvVars } from '@sveltejs/kit/env';

export const variables = defineEnvVars({
	API_URL: {
		description:
			'Base URL the server-side /api proxy forwards to. Optional: hooks.server.ts has a default.',
		// Pass the value through as-is, so a missing value stays undefined instead of failing startup.
		schema: (input) => input
	}
});
