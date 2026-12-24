export interface PriceStoryInput {
	currentPrice?: number;
	priceChange?: number;
	/** Range of the product's statistics, which cover 90 days. */
	priceMin?: number;
	priceMax?: number;
}

export interface PriceStoryLabel {
	text: string;
	variant: 'positive' | 'negative' | 'neutral' | 'highlight';
}

export function getPriceStory(input: PriceStoryInput): PriceStoryLabel | null {
	const { currentPrice, priceChange, priceMin, priceMax } = input;

	if (currentPrice == null) return null;

	// The range labels need a price that varied: a flat price is neither a low nor near one.
	if (priceMin != null && priceMax != null && priceMin !== priceMax && priceMin > 0) {
		if (currentPrice <= priceMin) {
			return { text: 'Lowest in 90 days', variant: 'highlight' };
		}
		if ((currentPrice - priceMin) / priceMin <= 0.05) {
			return { text: 'Near 90-day low', variant: 'positive' };
		}
	}

	if (priceChange != null && priceChange < 0) {
		return { text: 'Trending down', variant: 'positive' };
	}

	// Only a significant rise (>5%) is worth a label.
	if (priceChange != null && priceChange > 5) {
		return { text: 'Price rising', variant: 'negative' };
	}

	return null;
}
