import { error } from '@sveltejs/kit';
import { ApiError } from '#lib/api/client.ts';

/**
 * For a detail loader's `.catch`: a deleted item renders the 404 page. Any other failure is
 * rethrown unchanged.
 */
export function rethrowNotFound(what: string) {
	return (cause: unknown): never => {
		if (cause instanceof ApiError && cause.status === 404) error(404, `${what} not found`);
		throw cause;
	};
}
