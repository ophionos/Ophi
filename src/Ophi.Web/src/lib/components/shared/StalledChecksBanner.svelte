<script lang="ts">
	import { TriangleAlert } from 'lucide-svelte';
	import { formatDateTime } from '#lib/format.ts';

	let { since }: { since: string } = $props();
</script>

<div
	role="status"
	class="flex items-center gap-2 px-4 py-2 text-sm bg-warning/10 border-b border-warning/30 text-warning"
>
	<TriangleAlert size={16} class="shrink-0" />
	<span>
		No price checks since {formatDateTime(since)}. Prices may be out of date, and alerts will not
		fire until the Ophi worker runs again.
	</span>
</div>
