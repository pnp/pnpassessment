#nullable enable
using PnP.Core.Model;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;
using PnP.Core.Services;
using PnP.Scanning.Core.ClassicPages.Collection.List;
using PnP.Scanning.Core.ClassicPages.Contracts.List;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using SdkList = PnP.Core.Model.SharePoint.IList;

namespace PnP.Scanning.Core.PageDependencies.Collection;

/// <summary>
/// Reads the list item of a listed page the way the Pages component reads it: by id, through the list's data stream,
/// with the fields the Pages component classifies a page by and reads its web parts with. One reader serves one web,
/// and loads the web's lists once.
/// </summary>
/// <param name="pnp">The connection of the web.</param>
internal sealed class PageItemReader(PnPContext pnp)
{
    private Dictionary<Guid, SdkList>? libraries;

    /// <summary>
    /// The fields of one list item; null when the web has no list with the id, or SharePoint does not return the item
    /// once.
    /// </summary>
    /// <param name="libraryId">The library that holds the page.</param>
    /// <param name="itemId">The id of the page's list item.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    internal async Task<IReadOnlyDictionary<string, SourceField>?> ReadAsync(
        Guid libraryId,
        int itemId,
        CancellationToken cancellationToken)
    {
        if (libraries is null)
        {
            // The lists of the web with the properties the Pages component loads for them before it reads an item.
            await pnp.Web.LoadAsync(web => web.Lists.QueryProperties(
                list => list.Id,
                list => list.Title,
                list => list.TemplateType,
                list => list.BaseType,
                list => list.RootFolder.QueryProperties(folder => folder.ServerRelativeUrl)));
            Dictionary<Guid, SdkList> loaded = new();
            foreach (SdkList known in pnp.Web.Lists.AsRequested())
                loaded[known.Id] = known;
            libraries = loaded;
        }

        if (!libraries.TryGetValue(libraryId, out SdkList? library))
            return null;

        ListItemFieldBatch batch = await ListItemContentReader.LoadItemFieldsAsync(
            library,
            ListItemQueryBuilder.ForFileItem(itemId, skipUserInformation: true),
            null,
            cancellationToken);
        return batch.Items.Length == 1 ? batch.Items[0] : null;
    }
}
