import { describe, it, expect } from 'vitest';
import { safeReturnTo } from './returnTo';

describe('safeReturnTo', () => {
	it.each(['/dashboard', '/products/abc?days=30', '/dashboard?search=https%3A%2F%2Fshop.example'])(
		'should accept the same-origin path %s',
		(path) => {
			expect(safeReturnTo(path)).toBe(path);
		}
	);

	it.each([
		null,
		'',
		'dashboard',
		'https://evil.example/',
		'javascript:alert(1)',
		'//evil.example',
		'/..//evil.example',
		'/\\evil.example',
		'\\/evil.example',
		'/dashboard\\x',
		'/\t/evil.example',
		'/\n/evil.example',
		'/a\u0000b',
		'/a\u007fb',
		' /dashboard'
	])('should reject %j', (path) => {
		expect(safeReturnTo(path)).toBeNull();
	});
});
