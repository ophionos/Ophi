import { stamp } from './cache-policy.ts';

export interface FetchAndSaveDeps {
	fetch: (request: Request) => Promise<Response>;
	/** Opens the account cache this read belongs in. */
	open: () => Promise<{ put: (request: Request, response: Response) => Promise<void> }>;
	clearAccountData: () => Promise<unknown>;
	now: () => number;
}

/** A gateway answer (502-504): the server was not reached. Carries it for when no copy is saved. */
export class UpstreamDown extends Error {
	constructor(readonly response: Response) {
		super(`Upstream answered ${response.status}`);
	}
}

/**
 * The network half of network-first. A 200 is saved with a time stamp and a 401 clears the account
 * caches, both before the response is returned so the worker stays alive for them. Rejects only when
 * the network or the server behind a proxy fails: a cache that cannot be written (quota) never costs the page its response.
 */
export async function fetchAndSave(request: Request, deps: FetchAndSaveDeps): Promise<Response> {
	const response = await deps.fetch(request);
	if (response.status >= 502 && response.status <= 504) throw new UpstreamDown(response);
	if (response.status === 401) {
		await deps.clearAccountData().catch(() => {});
	} else if (response.status === 200) {
		// Reading the body is still the network: a cut connection rejects here.
		const copy = await stamp(response.clone(), deps.now());
		try {
			const cache = await deps.open();
			await cache.put(request, copy);
		} catch {
			// Not saved; offline then serves the previous copy, if there is one.
		}
	}
	return response;
}
