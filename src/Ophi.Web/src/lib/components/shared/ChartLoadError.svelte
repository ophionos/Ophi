<script lang="ts">
	interface Props {
		onRetry: () => void;
	}

	let { onRetry }: Props = $props();
</script>

<div class="absolute inset-0 flex flex-col items-center justify-center gap-2 text-sm">
	<p role="alert" class="text-gray-500 dark:text-gray-400">Could not load the chart</p>
	<button
		type="button"
		onclick={onRetry}
		class="min-h-11 px-4 font-medium text-white bg-brand rounded-md hover:bg-brand-hover"
	>
		Retry
	</button>
</div>
