using Ophi.Domain.Entities;
using Ophi.Domain.Enums;

namespace Ophi.Domain.Extensions;

public static class ProductExtensions
{
    extension(Product product)
    {
        public ProductUrl? GetPrimaryUrl() =>
            // Id breaks CreatedAt ties (one SaveChanges stamps a bulk import identically), so the
            // primary URL does not depend on the order EF loads the collection in.
            product.ProductUrls.OrderBy(pu => pu.CreatedAt).ThenBy(pu => pu.Id).FirstOrDefault();

        /// <summary>
        /// The URL whose price is the product price: the cheapest live URL in the product's currency. Null when
        /// none has a price. Use it for "where to buy at this price"; the primary URL may be a dearer store.
        /// </summary>
        public ProductUrl? GetBestPricedUrl() =>
            product.ProductUrls
                .Where(pu => pu.Status != ProductUrlStatus.Paused && pu.CurrentPrice != null &&
                             string.Equals(pu.Currency, product.Currency, StringComparison.OrdinalIgnoreCase))
                .OrderBy(pu => pu.CurrentPrice)
                .ThenBy(pu => pu.Id)
                .FirstOrDefault();
    }
}
