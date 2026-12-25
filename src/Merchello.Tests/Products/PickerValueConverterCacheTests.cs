using Merchello.Core.Products.ValueConverters;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PropertyEditors;
using Xunit;

namespace Merchello.Tests.Products;

public class PickerValueConverterCacheTests
{
    /// <summary>
    /// Umbraco keeps a cached value until the page itself is published again, so a product, collection or filter that was
    /// added, renamed or deleted since then would not show.
    /// </summary>
    [Fact]
    public void NoPicker_KeepsItsValueWithThePage()
    {
        var pickers = typeof(CollectionPickerValueConverter).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(IPropertyValueConverter).IsAssignableFrom(t))
            .ToList();

        pickers.Count.ShouldBeGreaterThanOrEqualTo(5);
        foreach (var picker in pickers)
        {
            var converter = (IPropertyValueConverter)Activator.CreateInstance(picker, Mock.Of<IServiceScopeFactory>())!;
            converter.GetPropertyCacheLevel(Mock.Of<IPublishedPropertyType>()).ShouldBe(PropertyCacheLevel.None, picker.Name);
        }
    }
}
