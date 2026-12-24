import { api } from '#lib/api/client.ts';

/**
 * Display-currency state: the user's preference plus the ECB rates to convert with. Display only
 * — see `#lib/utils/fx.ts`.
 */
let displayCurrency = $state<string | null>(null);
let rates = $state<Record<string, number>>({});
let asOf = $state<string | null>(null);
let loading: Promise<void> | null = null;
let loadedFor: string | null = null;
// Bumped by reset(), so a request started for the previous account writes nothing.
let generation = 0;

export const fx = {
	get displayCurrency() {
		return displayCurrency;
	},
	get rates() {
		return rates;
	},
	get asOf() {
		return asOf;
	},

	/**
	 * Loads the preference and, only when one is set, the rates. Idempotent per account: concurrent
	 * and repeated calls share one request pair, and a different `userId` starts over. A failure
	 * leaves conversion off without blocking the page, and the next call retries.
	 */
	load(userId?: string): Promise<void> {
		if (userId) {
			if (loadedFor && loadedFor !== userId) this.reset();
			loadedFor = userId;
		}
		const started = generation;
		loading ??= (async () => {
			try {
				const settings = await api.getSettings();
				if (started !== generation) return;
				displayCurrency = settings.displayCurrency ?? null;
				if (displayCurrency) await this.loadRates();
			} catch {
				if (started !== generation) return;
				displayCurrency = null;
				loading = null;
			}
		})();
		return loading;
	},

	async loadRates() {
		const started = generation;
		const result = await api.getFxRates();
		if (started !== generation) return;
		rates = result.rates;
		asOf = result.asOf ?? null;
	},

	/** After the user changes the setting. */
	async setDisplayCurrency(currency: string | null) {
		displayCurrency = currency;
		if (currency && Object.keys(rates).length === 0) {
			try {
				await this.loadRates();
			} catch {
				// conversion simply stays hidden until rates exist
			}
		}
	},

	/** Test/sign-out helper. */
	set(state: { displayCurrency: string | null; rates: Record<string, number>; asOf: string | null }) {
		displayCurrency = state.displayCurrency;
		rates = state.rates;
		asOf = state.asOf;
	},

	reset() {
		displayCurrency = null;
		rates = {};
		asOf = null;
		loading = null;
		loadedFor = null;
		generation++;
	}
};
