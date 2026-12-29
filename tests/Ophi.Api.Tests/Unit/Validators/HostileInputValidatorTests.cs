using FluentAssertions;
using Ophi.Api.Features.Alerts;
using Ophi.Api.Features.Baskets;
using Ophi.Api.Features.Comparisons;
using Ophi.Api.Features.Products;
using Ophi.Api.Features.Shipping;
using Ophi.Api.Features.Stores;
using Ophi.Api.Features.Tags;

namespace Ophi.Api.Tests.Unit.Validators;

public class HostileInputValidatorTests
{
    private static readonly StoreSelectorDto Selectors = new([".p"], [".n"], [".i"], null, null);

    [Theory]
    [InlineData("USD\n")]
    [InlineData("")]
    public void CreateProduct_WithABadCurrency_IsInvalid(string currency) =>
        new CreateProduct.Validator().Validate(new CreateProduct.Command("n", null, currency))
            .IsValid.Should().BeFalse();

    [Fact]
    public void CreateTag_WithATrailingNewlineColor_IsInvalid() =>
        new CreateTag.Validator().Validate(new CreateTag.Command("n", "#112233\n", null))
            .IsValid.Should().BeFalse();

    [Fact]
    public void UpdateTag_WithATrailingNewlineColor_IsInvalid() =>
        new UpdateTag.Validator().Validate(new UpdateTag.Command(Guid.NewGuid(), null, "#112233\n", null))
            .IsValid.Should().BeFalse();

    [Fact]
    public void PutShippingRate_WithATrailingNewlineCurrency_IsInvalid() =>
        new PutShippingRate.Validator().Validate(new PutShippingRate.Command("shop.example", 1m, "EUR\n", null))
            .IsValid.Should().BeFalse();

    [Fact]
    public void SetStoreAffiliate_WithATrailingNewlineParameter_IsInvalid() =>
        new SetStoreAffiliate.Validator().Validate(new SetStoreAffiliate.Command("amazon", "tag\n", "x"))
            .IsValid.Should().BeFalse();

    [Theory]
    [InlineData("shop\n", "EUR")]
    [InlineData("shop", "EUR\n")]
    public void CreateStore_WithATrailingNewline_IsInvalid(string storeId, string currency) =>
        new CreateStore.Validator().Validate(StoreCommand(storeId) with { CurrencyOverride = currency })
            .IsValid.Should().BeFalse();

    [Fact]
    public void ImportStore_WithATrailingNewlineStoreId_IsInvalid() =>
        new ImportStore.Validator().Validate(new ImportStore.Command("shop\n", "n", ["shop.example"], Selectors))
            .IsValid.Should().BeFalse();

    [Fact]
    public void CreateStore_WithANullStoreId_IsInvalid() =>
        new CreateStore.Validator().Validate(StoreCommand(null!)).IsValid.Should().BeFalse();

    [Fact]
    public void ImportStore_WithANullStoreId_IsInvalid() =>
        new ImportStore.Validator().Validate(new ImportStore.Command(null!, "n", ["shop.example"], Selectors))
            .IsValid.Should().BeFalse();

    [Fact]
    public void AddProductsToGroup_WithNullProductIds_IsInvalid() =>
        new AddProductsToGroup.Validator().Validate(new AddProductsToGroup.Command(Guid.NewGuid(), null!))
            .IsValid.Should().BeFalse();

    [Fact]
    public void CreateProduct_WithANullCustomField_IsInvalid() =>
        new CreateProduct.Validator().Validate(new CreateProduct.Command("n", CustomFields: [null!]))
            .IsValid.Should().BeFalse();

    [Fact]
    public void CreateProduct_WithANullCustomFieldName_IsInvalid() =>
        new CreateProduct.Validator().Validate(new CreateProduct.Command("n", CustomFields: [new(null!, "v")]))
            .IsValid.Should().BeFalse();

    [Theory]
    [InlineData("0.001", false)]
    [InlineData("10.005", false)]
    [InlineData("1e17", false)]
    [InlineData("0.01", true)]
    [InlineData("10.500", true)]
    public void AlertTargets_AreBoundedByTheColumn(string value, bool valid)
    {
        var target = decimal.Parse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);

        new CreateAlert.Validator().Validate(new CreateAlert.Command(Guid.NewGuid(), target, "below"))
            .IsValid.Should().Be(valid);
        new RedenominateAlert.Validator().Validate(new RedenominateAlert.Command(Guid.NewGuid(), target, "EUR"))
            .IsValid.Should().Be(valid);
        new CreateBasketAlert.Validator().Validate(new CreateBasketAlert.Command(Guid.NewGuid(), target, null))
            .IsValid.Should().Be(valid);
    }

    private static CreateStore.Command StoreCommand(string storeId) =>
        new(storeId, "n", ["shop.example"], Selectors);
}
