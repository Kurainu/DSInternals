using DSInternals.Common.Exceptions;
using DSInternals.Common.Schema;
using Microsoft.Database.Isam;

namespace DSInternals.DataStore;

public class LinkResolver
{
    // Column names:
    private const string LinkDNTColumn = "link_DNT";
    private const string BacklinkDNTColumn = "backlink_DNT";
    private const string LinkBaseColumn = "link_base";
    private const string LinkDataColumn = "link_data";
    private const string LinkMetadataColumn = "link_metadata";
    private const string LinkDeletedTimeColumn = "link_deltime";
    private const string LinkDeactivatedTimeColumn = "link_deactivetime";
    // Index of valid links post Recycle Bin feature
    private const string LinkIndex2008 = "link_present_active_index";
    // Index of valid links before the Recycle Bin feature
    private const string LinkIndex2003 = "link_present_index";
    // Index of valid links keyed by the back-link target, used to resolve the reverse direction (e.g. memberOf)
    private const string BacklinkIndex2008 = "backlink_present_active_index";

    private IsamDatabase _database;
    private DirectorySchema _schema;
    private Columnid _linkDNTColumnId;
    private Columnid _backlinkDNTColumnId;
    private Columnid _linkDataColumnId;
    private string _linkIndex;
    private string _backlinkIndex;

    public LinkResolver(IsamDatabase database, DirectorySchema schema)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _schema = schema ?? throw new ArgumentNullException(nameof(schema));

        var linkTable = database.Tables[ADConstants.LinkTableName];

        // Cache column IDs for faster lookups
        _linkDNTColumnId = linkTable.Columns[LinkDNTColumn].Columnid;
        _backlinkDNTColumnId = linkTable.Columns[BacklinkDNTColumn].Columnid;
        _linkDataColumnId = linkTable.Columns[LinkDataColumn].Columnid;

        // Fallback to the old index if the newer one does not exist
        bool contains2008Index = linkTable.Indices.Contains(LinkIndex2008);
        _linkIndex = contains2008Index ? LinkIndex2008 : LinkIndex2003;

        // The back-link index only exists in databases from Windows Server 2008 onwards
        _backlinkIndex = linkTable.Indices.Contains(BacklinkIndex2008) ? BacklinkIndex2008 : null;
    }

    public DNTag? GetLinkedDNTag(DNTag dnTag, string attributeName)
    {
        // Ignore the data and any additional links
        (DNTag backlink, _) = this.GetLinkedValues(dnTag, attributeName).FirstOrDefault();
        return backlink > DNTag.NotAnObject ? backlink : null;
    }

    public IEnumerable<DNTag> GetLinkedDNTags(DNTag dnTag, string attributeName)
    {
        // Ignore the data
        return this.GetLinkedValues(dnTag, attributeName).Select(link => link.Backlink);
    }

    public IEnumerable<(DNTag Backlink, byte[] LinkData)> GetLinkedValues(DNTag dnTag, string attributeName)
    {
        AttributeSchema? attribute = this._schema.FindAttribute(attributeName);

        if (attribute == null)
        {
            // If the schema does not contain this attribute at all, we pretend it has an empty value.
            yield break;
        }

        // Check that the attribute is DN or DN-Binary.
        if (!attribute.LinkId.HasValue)
        {
            throw new DirectoryObjectOperationException("This is not a linked value attribute.", attributeName);
        }

        using (var cursor = _database.OpenCursor(ADConstants.LinkTableName))
        {
            int linkBase = attribute.LinkBase.Value;
            cursor.CurrentIndex = _linkIndex;
            // Columns order in index: link_DNT, link_base, backlink_DNT, link_data
            cursor.FindRecords(MatchCriteria.EqualTo, Key.ComposeWildcard(dnTag, linkBase));

            // The cursor is now before the first record in the link_table
            while (cursor.MoveNext())
            {
                // TODO: Check if the link is deleted or expired.
                int rawBacklinkDNT = (int)cursor.IndexRecord[_backlinkDNTColumnId];
                DNTag backlinkDNT = unchecked((DNTag)rawBacklinkDNT);
                byte[] linkData = null;

                if (attribute.Syntax == AttributeSyntax.DNWithBinary)
                {
                    // Try to fetch the data as well
                    object foundValue = cursor.IndexRecord[_linkDataColumnId];
                    if (foundValue != DBNull.Value)
                    {
                        linkData = (byte[])foundValue;
                    }
                }

                // Return DN with binary
                yield return (backlinkDNT, linkData);
            }
        }
    }

    public IReadOnlyCollection<DNTag> GetReferrers(DNTag backlinkDNT, string forwardAttributeName)
    {
        // memberOf is the back-link of member, so the forward attribute is passed in and we return
        // the objects (e.g. groups) that link to backlinkDNT (e.g. a member account) through it.
        AttributeSchema? attribute = this._schema.FindAttribute(forwardAttributeName);

        if (attribute == null || !attribute.LinkBase.HasValue)
        {
            // If the schema does not contain this attribute or it is not a linked value, we pretend it has an empty value.
            return Array.Empty<DNTag>();
        }

        if (_backlinkIndex == null)
        {
            // The back-link index is missing in databases before Windows Server 2008, so the reverse direction cannot be looked up.
            return Array.Empty<DNTag>();
        }

        var referrers = new List<DNTag>();

        using (var cursor = _database.OpenCursor(ADConstants.LinkTableName))
        {
            int linkBase = attribute.LinkBase.Value;
            cursor.CurrentIndex = _backlinkIndex;
            cursor.FindRecords(MatchCriteria.EqualTo, Key.ComposeWildcard(backlinkDNT, linkBase));

            while (cursor.MoveNext())
            {
                // TODO: Check if the link is deleted or expired.
                int rawLinkDNT = (int)cursor.IndexRecord[_linkDNTColumnId];
                DNTag linkDNT = unchecked((DNTag)rawLinkDNT);
                referrers.Add(linkDNT);
            }
        }

        return referrers;
    }
}
