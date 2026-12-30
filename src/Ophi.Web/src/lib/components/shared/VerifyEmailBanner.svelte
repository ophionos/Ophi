<script lang="ts">
	import { api } from '#lib/api/client.ts';
	import { toast } from '#lib/stores/toast.svelte.ts';

	let { email }: { email: string } = $props();
	let sending = $state(false);
	let sent = $state(false);

	async function resend() {
		sending = true;
		try {
			await api.resendEmailVerification();
			sent = true;
		} catch (err) {
			toast.error(err instanceof Error ? err.message : 'Could not send the email');
		} finally {
			sending = false;
		}
	}
</script>

<div
	role="status"
	class="flex flex-wrap items-center justify-center gap-x-3 bg-warning/10 border-b border-warning/30 px-4 py-1 text-sm text-warning"
>
	<span class="wrap-anywhere">
		{sent ? 'A new link is on its way to' : 'Alert emails start after you open the link sent to'}
		<strong>{email}</strong>.
	</span>
	{#if !sent}
		<button
			onclick={resend}
			disabled={sending}
			class="inline-flex min-h-11 items-center font-semibold underline disabled:opacity-50"
		>
			Send it again
		</button>
	{/if}
</div>
