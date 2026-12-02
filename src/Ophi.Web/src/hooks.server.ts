import { API_URL } from '$app/env/private';
import { createHandle } from '#lib/server/handle.ts';

// Logic lives in #lib/server/handle.ts so it can be unit-tested without $app/env/private (vitest can't resolve it).
export const handle = createHandle(API_URL ?? 'http://localhost:5000');
