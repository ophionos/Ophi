// eslint-disable-next-line no-control-regex -- control characters are what it rejects
const UNSAFE = /\/\/|\\|[\u0000-\u001f\u007f-\u009f]/;

/** `value` if it is a path on this site, else null. It comes from the URL, so anyone can set it. */
export function safeReturnTo(value: string | null): string | null {
	return value && value.startsWith('/') && !UNSAFE.test(value) ? value : null;
}
