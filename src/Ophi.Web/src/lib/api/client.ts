import { session } from '#lib/stores/session.svelte.ts';

const VITE_API_URL = import.meta.env.VITE_API_URL;
if (!VITE_API_URL) throw new Error('VITE_API_URL is not configured. Set VITE_API_URL in your environment.');
export const API_BASE = VITE_API_URL;

export class ApiError extends Error {
	public readonly code: string;
	public readonly details: Record<string, string[]>;
	/** HTTP status of the response; 0 when no response exists (the offline guard). */
	public readonly status: number;

	constructor(code: string, message: string, details?: Record<string, string[]>, status = 0) {
		super(message);
		this.name = 'ApiError';
		this.code = code;
		this.status = status;
		// Normalize field names to lowercase for consistent frontend access
		this.details = ApiError.normalizeDetails(details);
	}

	private static normalizeDetails(details?: Record<string, string[]>): Record<string, string[]> {
		if (!details) return {};
		const normalized: Record<string, string[]> = {};
		for (const [key, value] of Object.entries(details)) {
			normalized[key.toLowerCase()] = value;
		}
		return normalized;
	}

	getFieldErrors(field: string): string[] {
		return this.details[field.toLowerCase()] ?? [];
	}

	hasFieldErrors(): boolean {
		return Object.keys(this.details).length > 0;
	}
}

/**
 * A 401 that means the sign-in ran out. The cookie check answers without a body; a 401 with another
 * message is a wrong password. `/auth/me` asks whether anyone is signed in, and a logout that is
 * already done needs no notice.
 */
function checkExpired(endpoint: string, status: number, message?: string): void {
	// Not during server rendering: the store is shared by every request there.
	if (status !== 401 || typeof window === 'undefined') return;
	if (endpoint === '/auth/me' || endpoint === '/auth/logout') return;
	if (!message || message === 'Authentication required') session.expire();
}

/** SvelteKit's origin check refuses a form upload in plain text, before it reaches the API. */
async function uploadError(response: Response): Promise<{ error?: string; message?: string }> {
	const text = await response.text().catch(() => '');
	if (response.status === 403 && text.startsWith('Cross-site')) {
		return {
			message:
				"The web server refused this upload: its ORIGIN setting does not match the address in your browser. Set ORIGIN to that address and restart the web server."
		};
	}
	try {
		return JSON.parse(text) ?? {};
	} catch {
		return {};
	}
}

class ApiClient {
	private fetchImpl: typeof fetch | null = null;

	withFetch(fetcher: typeof fetch): ApiClient {
		const scoped = new ApiClient();
		scoped.fetchImpl = fetcher;
		return scoped;
	}

	private async request<T>(endpoint: string, options: RequestInit = {}): Promise<T> {
		const method = (options.method ?? 'GET').toUpperCase();
		// Offline the app is read-only (saved copies from the service worker). Fail a change at once
		// with a clear message instead of a generic network error.
		if (method !== 'GET' && typeof navigator !== 'undefined' && navigator.onLine === false) {
			throw new ApiError('Offline', 'You are offline. Changes need a connection.');
		}

		const fetcher = this.fetchImpl ?? fetch;
		const response = await fetcher(`${API_BASE}${endpoint}`, {
			...options,
			credentials: 'include',
			cache: 'no-store',
			headers: {
				'Content-Type': 'application/json',
				'X-Requested-With': 'XMLHttpRequest',
				...options.headers
			}
		});

		if (!response.ok) {
			let error: { error?: string; message?: string; details?: Record<string, string[]> } = {};
			try {
				error = await response.json();
			} catch {
				// Non-JSON response body (e.g. 502 HTML gateway error)
			}
			checkExpired(endpoint, response.status, error.message);
			throw new ApiError(
				error.error || 'UnknownError',
				error.message || 'An error occurred',
				error.details,
				response.status
			);
		}

		if (response.status === 204) {
			return {} as T;
		}

		try {
			return (await response.json()) as T;
		} catch {
			// Some success responses have an empty body with no JSON to parse —
			// e.g. 202 Accepted from async endpoints like retry-scrape, which
			// return Results.Accepted() with no content. Treat as an empty result.
			return {} as T;
		}
	}

	// Auth
	async register(email: string, password: string, name: string) {
		return this.request<{ id: string; email: string; name: string }>('/auth/register', {
			method: 'POST',
			body: JSON.stringify({ email, password, name })
		});
	}

	async getRegistrationStatus() {
		return this.request<{ open: boolean }>('/auth/registration');
	}

	async login(email: string, password: string) {
		return this.request<{ id: string; email: string; name: string }>('/auth/login', {
			method: 'POST',
			body: JSON.stringify({ email, password })
		});
	}

	async logout() {
		return this.request('/auth/logout', { method: 'POST' });
	}

	async me() {
		return this.request<SessionUser>('/auth/me');
	}

	async forgotPassword(email: string) {
		return this.request<{ message: string }>('/auth/forgot-password', {
			method: 'POST',
			body: JSON.stringify({ email })
		});
	}

	async resetPassword(token: string, newPassword: string) {
		return this.request<{ message: string }>('/auth/reset-password', {
			method: 'POST',
			body: JSON.stringify({ token, newPassword })
		});
	}

	// Account (signed-in self-service)
	async changePassword(currentPassword: string, newPassword: string) {
		return this.request<{ message: string }>('/account/password', {
			method: 'PUT',
			body: JSON.stringify({ currentPassword, newPassword })
		});
	}

	// `pendingEmail` is set when the server mailed a confirmation link instead of changing the email.
	async updateProfile(data: { name: string; email: string; currentPassword?: string }) {
		return this.request<{ id: string; email: string; name: string; pendingEmail?: string | null }>(
			'/account/profile',
			{
				method: 'PUT',
				body: JSON.stringify(data)
			}
		);
	}

	async confirmEmailChange(token: string) {
		return this.request<{ email: string }>('/account/email/confirm', {
			method: 'POST',
			body: JSON.stringify({ token })
		});
	}

	async resendEmailVerification() {
		return this.request<void>('/account/email/verification', { method: 'POST' });
	}

	/** Ends every other session. This one gets a fresh cookie. */
	async signOutEverywhere(revokeApiKeys: boolean) {
		return this.request<{ apiKeysRevoked: number }>('/account/sign-out-everywhere', {
			method: 'POST',
			body: JSON.stringify({ revokeApiKeys })
		});
	}

	async deleteAccount(password: string) {
		return this.request<void>('/account', {
			method: 'DELETE',
			body: JSON.stringify({ password })
		});
	}

	// Products
	async getProducts(params?: GetProductsParams, signal?: AbortSignal) {
		const query = new URLSearchParams();
		if (params?.tagId) query.set('tagId', params.tagId);
		if (params?.search) query.set('search', params.search);
		if (params?.status) query.set('status', params.status);
		if (params?.sortBy) query.set('sortBy', params.sortBy);
		if (params?.sortDirection) query.set('sortDirection', params.sortDirection);
		if (params?.page) query.set('page', params.page.toString());
		if (params?.pageSize) query.set('pageSize', params.pageSize.toString());
		if (params?.includeSparkline) query.set('includeSparkline', 'true');
		if (params?.atLowest) query.set('atLowest', 'true');
		if (params?.favourite) query.set('favourite', 'true');
		if (params?.priceDrop) query.set('priceDrop', 'true');
		if (params?.hasAlerts) query.set('hasAlerts', 'true');
		if (params?.needsAction) query.set('needsAction', 'true');
		if (params?.nearTarget) query.set('nearTarget', 'true');
		if (params?.storeId) query.set('storeId', params.storeId);
		if (params?.includeCounts === false) query.set('includeCounts', 'false');
		const qs = query.toString();
		return this.request<ProductListResponse>(`/products${qs ? `?${qs}` : ''}`, { signal });
	}

	async addProduct(url: string) {
		return this.request<Product>('/products', {
			method: 'POST',
			body: JSON.stringify({ url })
		});
	}

	async createProduct(data: CreateProductRequest) {
		return this.request<Product>('/products/create', {
			method: 'POST',
			body: JSON.stringify(data)
		});
	}

	async updateProduct(id: string, data: UpdateProductRequest) {
		return this.request<Product>(`/products/${id}`, {
			method: 'PUT',
			body: JSON.stringify(data)
		});
	}

	async deleteProduct(id: string) {
		return this.request(`/products/${id}`, { method: 'DELETE' });
	}

	async getPriceHistory(productId: string, days = 30) {
		return this.request<PriceHistory>(`/products/${productId}/history?days=${days}`);
	}

	async getProduct(id: string) {
		return this.request<ProductDetail>(`/products/${id}`);
	}

	async addProductUrl(productId: string, url: string) {
		return this.request<ProductUrl>(`/products/${productId}/urls`, {
			method: 'POST',
			body: JSON.stringify({ url })
		});
	}

	async removeProductUrl(productId: string, urlId: string) {
		return this.request(`/products/${productId}/urls/${urlId}`, { method: 'DELETE' });
	}

	async getScrapeLog(productId: string, limit = 20) {
		return this.request<{ items: ScrapeLogEntry[] }>(`/products/${productId}/scrape-log?limit=${limit}`);
	}

	async retryScrapeProductUrl(productId: string, urlId: string) {
		return this.request(`/products/${productId}/urls/${urlId}/retry`, { method: 'POST' });
	}

	async resumeProductUrl(productId: string, urlId: string) {
		return this.request(`/products/${productId}/urls/${urlId}/resume`, { method: 'POST' });
	}

	// Anti-bot challenge sessions (operator opt-in; see docs/security.md)
	async getChallengeAvailability() {
		return this.request<{ available: boolean }>('/challenge/available');
	}

	async startChallenge(productId: string, urlId: string) {
		return this.request<{ host: string }>(`/products/${productId}/urls/${urlId}/challenge`, {
			method: 'POST'
		});
	}

	async getChallenge() {
		return this.request<ChallengeFrame>('/challenge');
	}

	async sendChallengeInput(input: ChallengeInput) {
		return this.request<void>('/challenge/input', { method: 'POST', body: JSON.stringify(input) });
	}

	async closeChallenge() {
		return this.request<void>('/challenge', { method: 'DELETE' });
	}

	// Tags
	async getTags(search?: string) {
		const query = new URLSearchParams();
		if (search) query.set('search', search);
		const qs = query.toString();
		return this.request<{ items: Tag[] }>(`/tags${qs ? `?${qs}` : ''}`);
	}

	async createTag(name: string, color?: string, weight?: number) {
		return this.request<Tag>('/tags', {
			method: 'POST',
			body: JSON.stringify({ name, color, weight })
		});
	}

	async updateTag(id: string, data: UpdateTagRequest) {
		return this.request<Tag>(`/tags/${id}`, {
			method: 'PUT',
			body: JSON.stringify(data)
		});
	}

	async deleteTag(id: string) {
		return this.request(`/tags/${id}`, { method: 'DELETE' });
	}

	async addTagToProduct(productId: string, tagId: string) {
		return this.request(`/products/${productId}/tags`, {
			method: 'POST',
			body: JSON.stringify({ tagId })
		});
	}

	async removeTagFromProduct(productId: string, tagId: string) {
		return this.request(`/products/${productId}/tags/${tagId}`, {
			method: 'DELETE'
		});
	}

	// Alerts
	async getAlerts() {
		return this.request<{ items: Alert[] }>('/alerts');
	}

	async createAlert(productId: string, targetPrice: number, condition: AlertCondition, inStockOnly = false) {
		return this.request<Alert>('/alerts', {
			method: 'POST',
			body: JSON.stringify({ productId, targetPrice, condition, inStockOnly })
		});
	}

	/**
	 * Moves a dormant alert onto its product's current currency with a new target.
	 *
	 * `expectedCurrency` is the currency the user was shown when they picked `targetPrice`. The
	 * server rejects the call if the product has re-anchored again since, rather than stamping the
	 * number with a denomination the user never saw.
	 */
	async redenominateAlert(id: string, targetPrice: number, expectedCurrency: string) {
		return this.request<Alert>(`/alerts/${id}/redenominate`, {
			method: 'POST',
			body: JSON.stringify({ targetPrice, expectedCurrency })
		});
	}

	/** Pauses (`false`) or resumes (`true`) an alert. Resuming can 422 `MaxAlertsReached`. */
	async setAlertActive(id: string, active: boolean) {
		return this.request<Alert>(`/alerts/${id}`, {
			method: 'PATCH',
			body: JSON.stringify({ active })
		});
	}

	async deleteAlert(id: string) {
		return this.request(`/alerts/${id}`, { method: 'DELETE' });
	}

	// Comparisons
	async getComparisonGroups() {
		return this.request<{ items: ComparisonGroup[] }>('/comparisons');
	}

	async getComparisonGroup(id: string, days = 30) {
		return this.request<ComparisonGroupDetail>(`/comparisons/${id}?days=${days}`);
	}

	async createComparisonGroup(name: string, description?: string) {
		return this.request<ComparisonGroup>('/comparisons', {
			method: 'POST',
			body: JSON.stringify({ name, description })
		});
	}

	async deleteComparisonGroup(id: string) {
		return this.request(`/comparisons/${id}`, { method: 'DELETE' });
	}

	async addProductToComparisonGroup(groupId: string, productId: string) {
		return this.request(`/comparisons/${groupId}/products`, {
			method: 'POST',
			body: JSON.stringify({ productId })
		});
	}

	async addProductsToComparisonGroup(groupId: string, productIds: string[]) {
		return this.request(`/comparisons/${groupId}/products/batch`, {
			method: 'POST',
			body: JSON.stringify({ productIds })
		});
	}

	async removeProductFromComparisonGroup(groupId: string, productId: string) {
		return this.request(`/comparisons/${groupId}/products/${productId}`, {
			method: 'DELETE'
		});
	}

	// Baskets
	async listBaskets() {
		return this.request<{ items: BasketSummary[] }>('/baskets');
	}

	async getBasket(id: string) {
		return this.request<Basket>(`/baskets/${id}`);
	}

	async createBasket(name: string, description?: string) {
		return this.request<Basket>('/baskets', {
			method: 'POST',
			body: JSON.stringify({ name, description })
		});
	}

	async updateBasket(id: string, name: string, description?: string) {
		return this.request<Basket>(`/baskets/${id}`, {
			method: 'PUT',
			body: JSON.stringify({ name, description })
		});
	}

	async deleteBasket(id: string) {
		return this.request(`/baskets/${id}`, { method: 'DELETE' });
	}

	/** Products already in the basket keep their quantity. */
	async addBasketItems(id: string, data: { productIds: string[]; quantity?: number }) {
		return this.request<Basket>(`/baskets/${id}/items`, {
			method: 'POST',
			body: JSON.stringify(data)
		});
	}

	async setBasketItemQuantity(id: string, productId: string, quantity: number) {
		return this.request<Basket>(`/baskets/${id}/items/${productId}`, {
			method: 'PUT',
			body: JSON.stringify({ quantity })
		});
	}

	async removeBasketItem(id: string, productId: string) {
		return this.request(`/baskets/${id}/items/${productId}`, { method: 'DELETE' });
	}

	async getBasketHistory(id: string, days = 30) {
		return this.request<BasketHistory>(`/baskets/${id}/history?days=${days}`);
	}

	async listBasketAlerts(id: string) {
		return this.request<{ items: BasketAlert[] }>(`/baskets/${id}/alerts`);
	}

	/** `host` null watches the best complete store. The currency comes from the watched total. */
	async createBasketAlert(id: string, data: { targetTotal: number; host: string | null }) {
		return this.request<BasketAlert>(`/baskets/${id}/alerts`, {
			method: 'POST',
			body: JSON.stringify(data)
		});
	}

	async setBasketAlertActive(id: string, alertId: string, active: boolean) {
		return this.request<BasketAlert>(`/baskets/${id}/alerts/${alertId}`, {
			method: 'PATCH',
			body: JSON.stringify({ active })
		});
	}

	async deleteBasketAlert(id: string, alertId: string) {
		return this.request(`/baskets/${id}/alerts/${alertId}`, { method: 'DELETE' });
	}

	// Stores
	async getStores(search?: string) {
		const query = new URLSearchParams();
		if (search) query.set('search', search);
		const qs = query.toString();
		return this.request<{ items: Store[]; total: number }>(`/stores${qs ? `?${qs}` : ''}`);
	}

	async createStore(data: CreateStoreRequest) {
		return this.request<Store>('/stores', {
			method: 'POST',
			body: JSON.stringify(data)
		});
	}

	async updateStore(id: string, data: UpdateStoreRequest) {
		return this.request<Store>(`/stores/${id}`, {
			method: 'PUT',
			body: JSON.stringify(data)
		});
	}

	async deleteStore(id: string) {
		return this.request(`/stores/${id}`, { method: 'DELETE' });
	}

	async testStore(storeId: string, testUrl: string) {
		return this.request<TestStoreResult>('/stores/test', {
			method: 'POST',
			body: JSON.stringify({ storeId, testUrl })
		});
	}

	async exportStore(id: string) {
		return this.request<StoreExport>(`/stores/${id}/export`);
	}

	async detectStore(url: string) {
		return this.request<DetectStoreResult>('/stores/detect', {
			method: 'POST',
			body: JSON.stringify({ url })
		});
	}

	async importStore(data: StoreImportRequest) {
		return this.request<{ id: string; storeId: string; name: string; createdAt: string }>(
			'/stores/import',
			{
				method: 'POST',
				body: JSON.stringify(data)
			}
		);
	}

	// Settings
	async getSettings() {
		return this.request<Settings>('/settings');
	}

	async updateSettings(data: UpdateSettingsRequest) {
		return this.request<Settings>('/settings', {
			method: 'PUT',
			body: JSON.stringify(data)
		});
	}

	// Shipping rates (per site host; never converted between currencies)
	async listShippingRates() {
		return this.request<{ items: ShippingRate[] }>('/shipping-rates');
	}

	/** Creates or replaces the rate. The server normalizes the host (lowercase, no "www."). */
	async putShippingRate(host: string, data: PutShippingRateRequest) {
		return this.request<ShippingRate>(`/shipping-rates/${encodeURIComponent(host)}`, {
			method: 'PUT',
			body: JSON.stringify(data)
		});
	}

	async deleteShippingRate(host: string) {
		return this.request(`/shipping-rates/${encodeURIComponent(host)}`, { method: 'DELETE' });
	}

	async testDiscordWebhook() {
		return this.request<TestDiscordWebhookResponse>('/settings/discord/test', {
			method: 'POST'
		});
	}

	/** ECB euro reference rates for display-currency conversion (display only). */
	async getFxRates() {
		return this.request<FxRates>('/fx-rates');
	}

	/** Sends a sample alert to the saved Telegram chat / Pushover user key / ntfy topic. */
	async testPushChannel(channel: PushChannel) {
		return this.request<TestDiscordWebhookResponse>(`/settings/${channel}/test`, {
			method: 'POST'
		});
	}

	/** Sends a test email. Takes no recipient — the server uses the signed-in user's own address. */
	async sendTestEmail() {
		return this.request<SendTestEmailResponse>('/settings/email/test', {
			method: 'POST'
		});
	}

	// Scrape Health
	async getScrapeHealth() {
		return this.request<ScrapeHealthResponse>('/scrape-health');
	}

	async setStoreAffiliate(storeId: string, data: SetStoreAffiliateRequest) {
		return this.request<{ storeId: string; affiliateParamName?: string; affiliateTag?: string }>(
			`/stores/${storeId}/affiliate`,
			{
				method: 'PUT',
				body: JSON.stringify(data)
			}
		);
	}

	// Notifications
	async getNotifications(params?: { unreadOnly?: boolean; page?: number; pageSize?: number }) {
		const query = new URLSearchParams();
		if (params?.unreadOnly) query.set('unreadOnly', 'true');
		if (params?.page) query.set('page', params.page.toString());
		if (params?.pageSize) query.set('pageSize', params.pageSize.toString());
		const qs = query.toString();
		return this.request<{ items: Notification[]; total: number; page: number; pageSize: number }>(`/notifications${qs ? `?${qs}` : ''}`);
	}

	async getNotificationCount() {
		return this.request<{ unread: number }>('/notifications/count');
	}

	async markNotificationRead(id: string) {
		return this.request(`/notifications/${id}/read`, { method: 'PUT' });
	}

	async markAllNotificationsRead() {
		return this.request('/notifications/read-all', { method: 'POST' });
	}

	// Webhooks
	async getWebhookTargets() {
		return this.request<WebhookTarget[]>('/webhooks');
	}

	async createWebhookTarget(data: CreateWebhookTargetRequest) {
		return this.request<WebhookTarget>('/webhooks', {
			method: 'POST',
			body: JSON.stringify(data)
		});
	}

	async updateWebhookTarget(id: string, data: UpdateWebhookTargetRequest) {
		return this.request<WebhookTarget>(`/webhooks/${id}`, {
			method: 'PUT',
			body: JSON.stringify(data)
		});
	}

	async deleteWebhookTarget(id: string) {
		return this.request(`/webhooks/${id}`, { method: 'DELETE' });
	}

	async testWebhookTarget(id: string) {
		return this.request<TestWebhookTargetResponse>(`/webhooks/${id}/test`, { method: 'POST' });
	}

	// API Keys
	async listApiKeys() {
		return this.request<ApiKeyInfo[]>('/api-keys');
	}

	async createApiKey(data: CreateApiKeyRequest) {
		return this.request<ApiKeyCreatedResponse>('/api-keys', {
			method: 'POST',
			body: JSON.stringify(data)
		});
	}

	async deleteApiKey(id: string) {
		return this.request(`/api-keys/${id}`, { method: 'DELETE' });
	}

	// Export/Import
	async exportProducts(format: 'csv' | 'json' = 'csv') {
		const response = await fetch(`${API_BASE}/products/export?format=${format}`, {
			credentials: 'include',
			cache: 'no-store',
			headers: { 'X-Requested-With': 'XMLHttpRequest' }
		});
		checkExpired('/products/export', response.status);
		if (!response.ok) throw new ApiError('ExportError', 'Failed to export products', undefined, response.status);
		return response;
	}

	/** With `preview` the server saves nothing and only reports what the import would do. */
	async importProducts(file: File, { preview = false } = {}) {
		const formData = new FormData();
		formData.append('file', file);
		const response = await fetch(`${API_BASE}/products/import${preview ? '?preview=true' : ''}`, {
			method: 'POST',
			credentials: 'include',
			cache: 'no-store',
			headers: { 'X-Requested-With': 'XMLHttpRequest' },
			body: formData
		});
		if (!response.ok) {
			const error = await uploadError(response);
			checkExpired('/products/import', response.status, error.message);
			throw new ApiError(
				error.error || 'ImportError',
				error.message || 'Failed to import products',
				undefined,
				response.status
			);
		}
		return response.json() as Promise<ImportProductsResponse>;
	}

	/** The whole account as one JSON file. Credentials are never included (see its `excluded`). */
	async exportBackup() {
		const response = await fetch(`${API_BASE}/account/backup`, {
			credentials: 'include',
			cache: 'no-store',
			headers: { 'X-Requested-With': 'XMLHttpRequest' }
		});
		checkExpired('/account/backup', response.status);
		if (!response.ok) throw new ApiError('ExportError', 'Failed to download backup', undefined, response.status);
		return response;
	}

	/**
	 * Merge-only restore: adds what the account lacks, never deletes or overwrites. With `preview` the
	 * server saves nothing and only reports what the restore would do.
	 */
	async importBackup(file: File, { preview = false } = {}) {
		const formData = new FormData();
		formData.append('file', file);
		const response = await fetch(`${API_BASE}/account/backup${preview ? '?preview=true' : ''}`, {
			method: 'POST',
			credentials: 'include',
			cache: 'no-store',
			headers: { 'X-Requested-With': 'XMLHttpRequest' },
			body: formData
		});
		if (!response.ok) {
			// Not always JSON: a 413 from the size limit is plain.
			const body = await uploadError(response);
			checkExpired('/account/backup', response.status, body.message);
			// Minimal-API 400s put the human text in `error`; ApiException responses use `message`.
			const message =
				body.message ??
				body.error ??
				(response.status === 413 ? 'The backup file is larger than this server accepts.' : 'Failed to restore backup');
			throw new ApiError('ImportError', message, undefined, response.status);
		}
		return response.json() as Promise<BackupImportResult>;
	}
}

export const api = new ApiClient();

export interface SessionUser {
	id: string;
	email: string;
	name: string;
	/** Alert mail waits until the link mailed to this address is opened. */
	emailUnverified?: boolean;
	/** Set while the worker is not running: when it last finished a round of price checks. */
	checksStalledSince?: string | null;
}

export interface BackupImportResult {
	settingsRestored: boolean;
	shippingRatesRestored: number;
	basketsRestored: number;
	basketAlertsAdded: number;
	tagsAdded: number;
	comparisonGroupsAdded: number;
	storesAdded: number;
	storesKept: number;
	productsAdded: number;
	productsSkipped: number;
	pricePointsAdded: number;
	alertsAdded: number;
	alertsPaused: number;
	warnings: string[];
}

// Types — enum unions hand-mirrored from backend.
//
// Wire format is camelCase (lower first letter, preserve rest) via Enum.ToApiString() in
// src/Ophi.Domain/Extensions/EnumExtensions.cs. Sources of truth:
//   ProductStatus  → src/Ophi.Domain/Enums/ProductStatus.cs
//   AlertCondition → src/Ophi.Domain/Enums/AlertCondition.cs
//   WebhookEvent   → src/Ophi.Infrastructure/Webhooks/IWebhookDispatchService.cs (WebhookEvents constants)
//   ApiKeyScope    → src/Ophi.Api/Features/ApiKeys (read/write literals)
//
// The .NET OpenAPI generator emits these fields as plain `string` (no enum constraint),
// so we hand-mirror the unions here. Keep these in sync with the backend source files above.
export type ProductStatus = 'active' | 'paused' | 'error' | 'pending';
export type AlertCondition = 'below' | 'above' | 'percentDrop';

export interface GetProductsParams {
	tagId?: string;
	search?: string;
	status?: ProductStatus;
	sortBy?: string;
	sortDirection?: string;
	page?: number;
	pageSize?: number;
	includeSparkline?: boolean;
	atLowest?: boolean;
	favourite?: boolean;
	priceDrop?: boolean;
	hasAlerts?: boolean;
	needsAction?: boolean;
	nearTarget?: boolean;
	storeId?: string;
	/** False skips the account-wide counts, which are then null. Default true. */
	includeCounts?: boolean;
}

export interface CustomField {
	name: string;
	value: string;
}

export interface ProductTag {
	id: string;
	name: string;
	color: string;
}

export interface Product {
	id: string;
	name: string;
	url: string;
	imageUrl?: string;
	currentPrice?: number;
	previousPrice?: number;
	priceChange?: number;
	/** Percent change over 7 days; null with less than 7 days of history. */
	change7d?: number | null;
	/** When the product's first price point was recorded. */
	trackedSince?: string | null;
	/** The store that gives the price had no price 7 days ago while the product had one. */
	newCheapestStore?: boolean;
	currency: string;
	lastChecked?: string;
	status: ProductStatus;
	isFavourite: boolean;
	isOutOfStock: boolean;
	storeCount: number;
	alertCount: number;
	tags: ProductTag[];
	customFields: CustomField[];
	sparkline?: { date: string; price: number }[];
	priceMin?: number;
	priceMax?: number;
	affiliateUrl?: string;
	checkIntervalMinutes?: number;
	hasPriceAnomaly?: boolean;
	attention?: ProductAttention | null;
	closestAlert?: AlertTarget | null;
	/** The URL whose price is the product price. */
	bestUrl?: string | null;
	/** The configured name of that URL's store, when it has one. */
	bestStoreName?: string | null;
	/** When a scrape last read a price, across the product's URLs. */
	lastSucceededAt?: string | null;
}

/** `total` and `items` follow the filters; every `*Count`, `productCount`, `urlCount` and `stores` is account-wide. The counts are null with `includeCounts: false`. */
export interface ProductListResponse {
	items: Product[];
	total: number;
	page: number;
	pageSize: number;
	atLowestCount: number | null;
	priceDropCount: number | null;
	withAlertsCount: number | null;
	needsActionCount: number | null;
	nearTargetCount: number | null;
	productCount: number | null;
	urlCount: number | null;
	stores: { storeId: string; name: string }[];
}

/** Worst first. The first four need the user; out of stock and paused are information only. */
export type AttentionKind =
	| 'blocked'
	| 'priceNotFound'
	| 'failing'
	| 'priceAnomaly'
	| 'outOfStock'
	| 'paused';

/** The product's worst URL state and the URL to act on. */
export interface ProductAttention {
	kind: AttentionKind;
	isAction: boolean;
	productUrlId: string;
	url: string;
	consecutiveFailures: number;
	backoffUntil?: string | null;
	lastError?: string | null;
}

/** The alert target nearest the price. A gap of zero or less means the target is reached. */
export interface AlertTarget {
	alertId: string;
	condition: 'below' | 'above';
	targetPrice: number;
	gap: number;
	isNear: boolean;
}

export interface ChallengeFrame {
	state: 'none' | 'active' | 'solved';
	/** Base64 JPEG of the 1920x1080 remote page, while active. */
	image?: string;
	host?: string;
}

/** Pointer coordinates are in the remote 1920x1080 viewport. */
export type ChallengeInput =
	| { kind: 'down' | 'up'; x: number; y: number }
	| { kind: 'text'; text: string }
	| { kind: 'key'; key: string };

export interface ProductUrl {
	id: string;
	url: string;
	affiliateUrl?: string;
	storeId?: string;
	currentPrice?: number;
	currency: string;
	lastCheckedAt?: string;
	lastError?: string;
	failureCount: number;
	status: string;
	suspiciousReason?: string;
	isOutOfStock: boolean;
	/** Flat shipping for this URL's site; 0 = no rate for the host OR the free-above threshold was reached. */
	shippingCost?: number | null;
	/** price + shipping; null while a price exists means the site's rate is in another currency. */
	landedPrice?: number | null;
}

export interface ProductDetail extends Product {
	landedPrice?: number | null;
	shippingCost?: number | null;
	landedHost?: string | null;
	urls: ProductUrl[];
	comparisonGroupId?: string;
	hasCurrencyMismatch: boolean;
	statistics: {
		min: number;
		max: number;
		average: number;
		current?: number;
	};
	alerts: ProductAlert[];
}

export interface ProductAlert {
	id: string;
	targetPrice: number;
	condition: AlertCondition;
	active: boolean;
	lastTriggered?: string;
	/** Denomination of `targetPrice` — not always the product's currency. Format the target with this. */
	currency: string;
	/** True when the target's currency no longer matches the product's, so the alert is dormant. */
	hasCurrencyMismatch: boolean;
	/** What a percent-drop alert measures from, in the product's currency: the highest price since it was set, resumed or last fired. */
	referencePrice?: number | null;
	/** Follows only the prices of stores that have it in stock. */
	inStockOnly?: boolean;
}

export interface PriceHistory {
	productId: string;
	productName: string;
	history: { date: string; price: number }[];
	urlHistories?: UrlHistory[];
	hasCurrencyMismatch: boolean;
	statistics: {
		min: number;
		max: number;
		average: number;
		current?: number;
	};
}

export interface UrlHistory {
	productUrlId: string;
	url: string;
	currency: string;
	history: PriceHistoryPoint[];
}

export interface Alert {
	id: string;
	productId: string;
	productName: string;
	currentPrice?: number;
	targetPrice: number;
	condition: AlertCondition;
	active: boolean;
	lastTriggered?: string;
	/** Denomination of `targetPrice`. */
	currency: string;
	/** Denomination of `currentPrice`. */
	productCurrency: string;
	/** True when the two differ and the alert is therefore dormant. */
	hasCurrencyMismatch: boolean;
	/** What a percent-drop alert measures from, in the product's currency: the highest price since it was set, resumed or last fired. */
	referencePrice?: number | null;
	/** Follows only the prices of stores that have it in stock. */
	inStockOnly?: boolean;
	productImageUrl?: string;
}

export interface Tag {
	id: string;
	name: string;
	color: string;
	weight: number;
	productCount: number;
}

export interface UpdateTagRequest {
	name?: string;
	color?: string;
	weight?: number;
}

export interface ComparisonGroup {
	id: string;
	name: string;
	productCount: number;
	// The card preview. Absent on a group the create call just returned.
	bestPriceProductId?: string | null;
	bestPriceProductName?: string | null;
	bestPrice?: number | null;
	currency?: string | null;
	bestLandedProductId?: string | null;
	bestLandedProductName?: string | null;
	bestLandedPrice?: number | null;
	sparkline?: { date: string; price: number }[];
}

export interface ComparisonGroupDetail {
	id: string;
	name: string;
	description?: string;
	products: ComparisonProduct[];
	bestPriceProductId?: string;
	bestPrice?: number;
	bestLandedProductId?: string | null;
	bestLandedPrice?: number | null;
	updatedAt: string;
}

export interface ComparisonProduct {
	id: string;
	name: string;
	url: string;
	affiliateUrl?: string;
	imageUrl?: string;
	currentPrice?: number;
	currency: string;
	isBestPrice: boolean;
	landedPrice?: number | null;
	shippingCost?: number | null;
	/** The site host the landed price came from; its rate (if any) is in the user's shipping rates. */
	landedHost?: string | null;
	isBestLandedPrice?: boolean;
	priceHistory: PriceHistoryPoint[];
	customFields: CustomField[];
}

export interface PriceHistoryPoint {
	date: string;
	price: number;
}

// Store types
export interface StoreSelectors {
	priceSelectors: string[];
	nameSelectors: string[];
	imageSelectors: string[];
	priceRegexPatterns?: string[];
	imageRegexPatterns?: string[];
	priceJsonPaths?: string[];
	nameJsonPaths?: string[];
	imageJsonPaths?: string[];
}

export interface Store {
	id?: string;
	storeId: string;
	name: string;
	domainPatterns: string[];
	selectors: StoreSelectors;
	isBuiltIn: boolean;
	isAutoCreated?: boolean;
	createdAt?: string;
	priceLocale: string;
	requiresJavaScript: boolean;
	currencyOverride?: string;
	affiliateParamName?: string;
	affiliateTag?: string;
	customUserAgent?: string;
}

export interface CreateStoreRequest {
	storeId: string;
	name: string;
	domainPatterns: string[];
	selectors: StoreSelectors;
	priceLocale?: string;
	requiresJavaScript?: boolean;
	currencyOverride?: string;
	affiliateParamName?: string;
	affiliateTag?: string;
	customUserAgent?: string;
}

export interface CreateProductRequest {
	name: string;
	imageUrl?: string;
	currency?: string;
	customFields?: CustomField[];
}

export interface UpdateProductRequest {
	name?: string;
	imageUrl?: string;
	status?: ProductStatus;
	isFavourite?: boolean;
	customFields?: CustomField[];
	checkIntervalMinutes?: number | null;
}

export interface UpdateStoreRequest {
	name: string;
	domainPatterns: string[];
	selectors: StoreSelectors;
	priceLocale?: string;
	requiresJavaScript?: boolean;
	currencyOverride?: string;
	affiliateParamName?: string;
	affiliateTag?: string;
	customUserAgent?: string;
}

export interface TestStoreResult {
	success: boolean;
	extractedName?: string;
	extractedPrice?: number;
	extractedImageUrl?: string;
	currency?: string;
	detectedSelector?: string;
	error?: string;
}

export interface Notification {
	id: string;
	title: string;
	message: string;
	type: string;
	isRead: boolean;
	productId?: string;
	productName?: string;
	basketId?: string;
	createdAt: string;
}

export interface ScrapeLogEntry {
	id: string;
	success: boolean;
	price?: number;
	error?: string;
	durationMs: number;
	url?: string;
	isOutOfStock: boolean;
	storeDomain: string;
	createdAt: string;
}

export interface ScrapeHealthResponse {
	domains: DomainHealth[];
	summary: ScrapeHealthSummary;
}

export interface DomainHealth {
	domain: string;
	totalScrapes: number;
	successCount: number;
	failureCount: number;
	successRate: number;
	scrapesToday: number;
	p50DurationMs: number;
	p95DurationMs: number;
	lastFailureMessage?: string;
	lastFailureAt?: string;
	lastScrapeAt?: string;
}

export interface ScrapeHealthSummary {
	totalDomains: number;
	totalScrapes7d: number;
	/** Null when no scrapes fall in the window — render as "no data", not 100%. `0` is a real all-failed rate. */
	overallSuccessRate: number | null;
	domainsHealthy: number;
	domainsDegraded: number;
	domainsUnhealthy: number;
}

export interface StoreExport {
	version: number;
	storeId: string;
	name: string;
	domainPatterns: string[];
	selectors: StoreSelectors;
	priceLocale: string;
	requiresJavaScript: boolean;
	currencyOverride?: string;
}

export interface DetectStoreResult {
	success: boolean;
	storeName?: string;
	domain?: string;
	selectors?: {
		priceSelectors: string[];
		nameSelectors: string[];
		imageSelectors: string[];
		priceRegexPatterns?: string[];
		priceJsonPaths?: string[];
		nameJsonPaths?: string[];
		imageJsonPaths?: string[];
	};
	error?: string;
}

export interface StoreImportRequest {
	storeId: string;
	name: string;
	domainPatterns: string[];
	selectors: StoreSelectors;
	priceLocale?: string;
	requiresJavaScript?: boolean;
	currencyOverride?: string;
}

export interface Settings {
	affiliatesEnabled: boolean;
	defaultCheckIntervalMinutes?: number;
	pageFetchDelaySeconds?: number;
	scrapeCacheTtlMinutes?: number;
	discordWebhookConfigured: boolean;
	discordNotificationsEnabled: boolean;
	anomalyThresholdPercent?: number;
	autoPauseAfterFailures?: number;
	/** Whether the server has SMTP set up. Server-level config — no credentials are exposed. */
	emailConfigured: boolean;
	/** The account's own opt-in for alert email. Independent of `emailConfigured`. */
	emailNotificationsEnabled: boolean;
	/** The server has a Telegram bot token. Hide the Telegram card otherwise. */
	telegramAvailable: boolean;
	/** Bot to message for a chat id; null when the operator didn't set TELEGRAM_BOT_USERNAME. */
	telegramBotUsername?: string | null;
	/** A chat id is saved. The id itself is never returned. */
	telegramConfigured: boolean;
	telegramNotificationsEnabled: boolean;
	pushoverAvailable: boolean;
	/** A user key is saved. The key itself is never returned. */
	pushoverConfigured: boolean;
	pushoverNotificationsEnabled: boolean;
	/** A topic URL is saved. The URL itself is never returned. ntfy needs no server setup. */
	ntfyConfigured: boolean;
	ntfyNotificationsEnabled: boolean;
	/** ISO code prices are also shown in (≈ …). Null = off. */
	displayCurrency?: string | null;
	/** Rank and show prices including shipping. */
	showLandedPrices: boolean;
}

export interface BasketSummary {
	id: string;
	name: string;
	description?: string | null;
	itemCount: number;
	updatedAt: string;
	bestStore: string | null;
	bestTotal: number | null;
	bestCurrency: string | null;
}

export interface BasketItem {
	productId: string;
	productName: string;
	imageUrl?: string | null;
	quantity: number;
}

export interface BasketStoreItem {
	productId: string;
	price: number | null;
	currency: string | null;
}

/** One site's cost for the basket. `currency`/`subtotal`/`total` are null when the site mixes currencies. */
export interface BasketStore {
	host: string;
	currency: string | null;
	items: BasketStoreItem[];
	subtotal: number | null;
	/** 0 both for "no rate" and "free above reached"; null when the rate is in another currency. */
	shipping: number | null;
	total: number | null;
	complete: boolean;
	missingCount: number;
}

export interface BasketSplitLine {
	productId: string;
	host: string | null;
	price: number | null;
}

export interface BasketSplit {
	currency: string;
	lines: BasketSplitLine[];
	shipping: { host: string; shipping: number | null }[];
	total: number | null;
	complete: boolean;
}

export interface Basket {
	id: string;
	name: string;
	description?: string | null;
	createdAt: string;
	updatedAt: string;
	items: BasketItem[];
	stores: BasketStore[];
	bestStore: string | null;
	split: BasketSplit | null;
}

/** The basket total at one store over time: change points only, the last one at "now". */
export interface BasketHistorySeries {
	host: string;
	currency: string;
	points: { date: string; total: number }[];
}

export interface BasketHistory {
	days: number;
	series: BasketHistorySeries[];
}

/** Fires when the watched total is at or under `targetTotal`. */
export interface BasketAlert {
	id: string;
	basketId: string;
	/** The watched site; null watches the best complete store. */
	host: string | null;
	targetTotal: number;
	currency: string;
	active: boolean;
	lastTriggered: string | null;
	triggerCount: number;
	createdAt: string;
	/** The store watched now and its total; null when it has no total to compare. */
	watchedHost: string | null;
	watchedTotal: number | null;
	watchedCurrency: string | null;
	/** The watched total is in another currency than the target: the alert cannot fire. */
	hasCurrencyMismatch: boolean;
}

export interface ShippingRate {
	host: string;
	amount: number;
	currency: string;
	freeAbove?: number | null;
}

export interface PutShippingRateRequest {
	amount: number;
	currency: string;
	freeAbove?: number | null;
}

export interface FxRates {
	base: string;
	/** ECB publication date; null until the worker has fetched once. */
	asOf?: string | null;
	/** Units per 1 EUR. A currency missing here gets no conversion. */
	rates: Record<string, number>;
	/** Currencies a user may pick as display currency. */
	supported: string[];
}

export type PushChannel = 'telegram' | 'pushover' | 'ntfy';

export interface SendTestEmailResponse {
	success: boolean;
	error?: string;
	/** The signed-in user's own address; the API never accepts a recipient from the caller. */
	sentTo?: string;
}

export interface UpdateSettingsRequest {
	showLandedPrices?: boolean;
	affiliatesEnabled?: boolean;
	defaultCheckIntervalMinutes?: number;
	pageFetchDelaySeconds?: number;
	scrapeCacheTtlMinutes?: number;
	discordWebhookUrl?: string;
	discordNotificationsEnabled?: boolean;
	anomalyThresholdPercent?: number;
	autoPauseAfterFailures?: number;
	emailNotificationsEnabled?: boolean;
	/** "" clears it. */
	telegramChatId?: string;
	telegramNotificationsEnabled?: boolean;
	/** "" clears it. */
	pushoverUserKey?: string;
	pushoverNotificationsEnabled?: boolean;
	/** "" clears it. */
	ntfyTopicUrl?: string;
	ntfyNotificationsEnabled?: boolean;
	/** "" turns conversion off. */
	displayCurrency?: string;
}

export interface TestDiscordWebhookResponse {
	success: boolean;
	error?: string;
}

export interface SetStoreAffiliateRequest {
	affiliateParamName?: string;
	affiliateTag?: string;
}

export type WebhookEvent = 'alert_fired' | 'price_changed' | 'scrape_failed' | 'basket_alert_fired';

export interface WebhookTarget {
	id: string;
	name: string;
	url: string;
	events: WebhookEvent[];
	isEnabled: boolean;
	createdAt: string;
}

export interface CreateWebhookTargetRequest {
	name: string;
	url: string;
	events: WebhookEvent[];
	isEnabled?: boolean;
}

export interface UpdateWebhookTargetRequest {
	name: string;
	url: string;
	events: WebhookEvent[];
	isEnabled: boolean;
}

export interface TestWebhookTargetResponse {
	success: boolean;
	error?: string;
}

export type ApiKeyScope = 'read' | 'write';

export interface ApiKeyInfo {
	id: string;
	name: string;
	scopes: ApiKeyScope[];
	lastUsedAt?: string;
	expiresAt?: string;
	createdAt: string;
}

export interface ApiKeyCreatedResponse {
	id: string;
	name: string;
	scopes: ApiKeyScope[];
	key: string;
	expiresAt?: string;
	createdAt: string;
}

export interface CreateApiKeyRequest {
	name: string;
	scopes: ApiKeyScope[];
	expiresAt?: string;
}

export interface ImportProductsResponse {
	added: number;
	skipped: number;
	errors: string[];
}
