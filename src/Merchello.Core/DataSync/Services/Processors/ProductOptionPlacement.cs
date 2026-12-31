using Merchello.Core.DataSync.Models;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Parameters;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// What becomes of the rows and the variants when a file adds an option to a product.
/// </summary>
/// <param name="Options">All options of the product with the changes of the file.</param>
/// <param name="Rows">The combination of each row, and the existing variant that goes on as it. A row that does not say
/// which combination it is, or repeats one, is not in here.</param>
/// <param name="RemovedVariants">Existing variants without a row of their own, for which no combination is left.</param>
internal sealed record ProductOptionPlacement(
    List<SaveProductOptionDto> Options,
    Dictionary<DataSyncMappedRow, ProductVariantAssignment> Rows,
    List<Product> RemovedVariants);
