/*
 * Fixture data for the component gallery only. The evidence uses the illustrative fictional example from the product brief:
 * DiscountPolicy.Evaluate in pricing-core, called from checkout-api.
 */
export const keyPolicy = { enabled: true, defaultLifetimeDays: 90, maximumLifetimeDays: 365 };

/** Cited source ranges for the citation chips. */
export const evidence: { repository: string; path: string; lines: [number, number] }[] = [
  { repository: 'acme/pricing-core', path: 'src/Pricing/DiscountPolicy.cs', lines: [42, 50] },
  { repository: 'acme/checkout-api', path: 'src/Checkout/QuoteHandler.cs', lines: [88, 91] },
];
