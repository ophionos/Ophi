import { describe, it, expect } from 'vitest';
import { getPriceStory } from './priceStory';

describe('getPriceStory', () => {
	it('should return "Lowest in 90 days" when the price is at the range minimum', () => {
		expect(getPriceStory({ currentPrice: 50, priceMin: 50, priceMax: 100 })).toEqual({
			text: 'Lowest in 90 days',
			variant: 'highlight'
		});
	});

	it('should prefer "Lowest in 90 days" over "Trending down" when at the minimum', () => {
		const result = getPriceStory({ currentPrice: 50, priceMin: 50, priceMax: 100, priceChange: -10 });

		expect(result?.text).toBe('Lowest in 90 days');
	});

	it('should not say "Lowest" when the price never varied', () => {
		expect(getPriceStory({ currentPrice: 100, priceMin: 100, priceMax: 100 })).toBeNull();
	});

	it('should return "Near 90-day low" when within 5% of the minimum', () => {
		expect(getPriceStory({ currentPrice: 52, priceMin: 50, priceMax: 100 })).toEqual({
			text: 'Near 90-day low',
			variant: 'positive'
		});
	});

	it('should return "Trending down" for a negative price change away from the low', () => {
		const result = getPriceStory({ currentPrice: 90, priceMin: 50, priceMax: 100, priceChange: -3 });

		expect(result).toEqual({ text: 'Trending down', variant: 'positive' });
	});

	it('should return "Price rising" for a rise above 5%', () => {
		const result = getPriceStory({ currentPrice: 150, priceMin: 100, priceMax: 150, priceChange: 15 });

		expect(result).toEqual({ text: 'Price rising', variant: 'negative' });
	});

	it('should return null when there is no current price', () => {
		expect(getPriceStory({})).toBeNull();
	});
});
