<script lang="ts">
	let { history }: { history: { label?: string }[] } = $props();
</script>

<p data-testid="chart-series">{history[0]?.label}</p>
