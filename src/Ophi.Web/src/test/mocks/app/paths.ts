// Mock for $app/paths. Mirrors SvelteKit 3 with no base path: a pathname has no leading slash
// ('dashboard' -> '/dashboard'); a route ID ('/') starts with one and passes through.
export function resolve(path: string): string {
	return path.startsWith('/') ? path : `/${path}`;
}
