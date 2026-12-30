let expired = $state(false);

/** Set when the API refuses a request because the sign-in ran out. The layout says so. */
export const session = {
	get expired() {
		return expired;
	},
	expire() {
		expired = true;
	},
	reset() {
		expired = false;
	}
};
