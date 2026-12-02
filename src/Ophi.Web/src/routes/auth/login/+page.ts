import type { PageLoad } from './$types';
import { loadRegistrationOpen } from '#lib/utils/registration.ts';

export const load: PageLoad = async ({ fetch }) => ({
	registrationOpen: await loadRegistrationOpen(fetch)
});
