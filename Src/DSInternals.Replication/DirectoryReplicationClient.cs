using System.DirectoryServices.Protocols;
using System.Globalization;
using System.Net;
using System.Security.Principal;
using DSInternals.Common;
using DSInternals.Common.Cryptography;
using DSInternals.Common.Data;
using DSInternals.Common.Exceptions;
using DSInternals.Common.Schema;
using DSInternals.Replication.Interop;
using DSInternals.Replication.Model;

namespace DSInternals.Replication;

/// <summary>
/// Provides methods for connecting to a domain controller and replicating directory objects.
/// </summary>
public class DirectoryReplicationClient : IDisposable, IKdsRootKeyResolver
{
    /// <summary>
    /// Service principal name (SPN) of the destination server.
    /// </summary>
    private const string ServicePrincipalNameFormat = "ldap/{0}";

    /// <summary>
    /// Named pipe used for DRSR communication.
    /// </summary>
    private const string DrsNamedPipeName = @"\pipe\lsass";

    /// <summary>
    /// Prefix of the configuration naming context.
    /// </summary>
    private const string ConfigurationNamingContextPrefix = "CN=Configuration,DC=";

    /// <summary>
    /// Prefix of the schema naming context.
    /// </summary>
    private const string SchemaNamingContextPrefix = "CN=Schema,CN=Configuration,DC=";

    /// <summary>
    /// Identifier of Windows Server 2000 dcpromo.
    /// </summary>
    private static readonly Guid DcPromoGuid2k = new("6abec3d1-3054-41c8-a362-5a0c5b7d5d71");

    /// <summary>
    /// Identifier of Windows Server 2003+ dcpromo.
    /// </summary>
    private static readonly Guid DcPromoGuid2k3 = new("6afab99c-6e26-464a-975f-f58f105218bc");

    /// <summary>
    /// Non-DC client identifier.
    /// </summary>
    private static readonly Guid NtdsApiClientGuid = new("e24d201a-4fd6-11d1-a3da-0000f875ae0d");

    private bool _isFullSchemaLoaded = false;
    private RpcBinding _rpcBinding;
    private DrsConnection _drsConnection;
    private readonly string _server;
    private readonly NetworkCredential _credential;
    private readonly Lazy<LdapConnection> _ldapConnection;
    private IKdsRootKeyResolver _rootKeyResolver;
    private readonly Lazy<(string DomainNamingContext, string NetBIOSDomainName)> _domainInfo;
    private readonly Lazy<string[]> _namingContexts;
    private readonly Lazy<DirectorySecretDecryptor> _secretDecryptor;
    private EventHandler<SessionKeyChangedEventArgs> _sessionKeyChangedHandler;

    /// <summary>
    /// The domain naming context of the connected server.
    /// </summary>
    public string DomainNamingContext => _domainInfo.Value.DomainNamingContext;

    /// <summary>
    /// The NetBIOS domain name of the connected server.
    /// </summary>
    public string NetBIOSDomainName => _domainInfo.Value.NetBIOSDomainName;

    /// <summary>
    /// The naming contexts (partitions) hosted by the connected server.
    /// </summary>
    public string[] NamingContexts => _namingContexts.Value;

    /// <summary>
    /// The configuration naming context of the connected server.
    /// </summary>
    public string ConfigurationNamingContext
    {
        get
        {
            // TODO: It would be more elegant to load the ConfigNC based on its GUID.
            return this.NamingContexts.
                Where(context => context.StartsWith(ConfigurationNamingContextPrefix, StringComparison.InvariantCultureIgnoreCase)).
                First();
        }
    }

    /// <summary>
    /// The schema naming context of the connected server.
    /// </summary>
    public string SchemaNamingContext
    {
        get
        {
            return this.NamingContexts.
                Where(context => context.StartsWith(SchemaNamingContextPrefix, StringComparison.InvariantCultureIgnoreCase)).
                First();
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DirectoryReplicationClient"/> class.
    /// </summary>
    /// <param name="server">The FQDN or IP address of the domain controller.</param>
    /// <param name="credential">The credentials to use for authentication.</param>
    public DirectoryReplicationClient(string server, NetworkCredential credential = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        var schema = BaseSchema.Create();
        // Retained so a single object's memberOf back-link can be read over LDAP on demand.
        this._server = server;
        this._credential = credential;
        this._ldapConnection = new Lazy<LdapConnection>(this.CreateLdapConnection);
        this._rpcBinding = new RpcBinding(server, RpcProtseq.ncacn_ip_tcp);
        string spn = String.Format(CultureInfo.InvariantCulture, ServicePrincipalNameFormat, server);
        this._rpcBinding.AuthenticateAs(spn, credential, RpcAuthenticationLevel.PacketPrivacy, RpcAuthenticationType.Negotiate);
        this._drsConnection = new DrsConnection(this._rpcBinding.DangerousGetHandle(), NtdsApiClientGuid, schema);

        // The replication client can fetch root keys. Cache them for performance.
        this._rootKeyResolver = new KdsRootKeyCache(this);

        // Lazily fetch domain info, naming contexts, and the secret decryptor on first access.
        this._domainInfo = new Lazy<(string, string)>(this.LoadDomainInfo);
        this._namingContexts = new Lazy<string[]>(() => this._drsConnection.ListNamingContexts());
        this._secretDecryptor = new Lazy<DirectorySecretDecryptor>(() =>
        {
            var decryptor = new ReplicationSecretDecryptor(this._drsConnection.SessionKey);

            // The RPC session key can be renegotiated mid-replication. Forward those changes to the
            // decryptor so it always tries the current key (while retaining the previous ones).
            this._sessionKeyChangedHandler = (sender, e) => decryptor.ChangeSessionKey(e.SessionKey);
            this._drsConnection.SessionKeyChanged += this._sessionKeyChangedHandler;

            return decryptor;
        });
    }

    /// <summary>
    /// Gets the replication cursors for the specified naming context.
    /// </summary>
    /// <param name="namingContext">The naming context to retrieve replication cursors for.</param>
    /// <returns>An array of replication cursors.</returns>
    public ReplicationCursor[] GetReplicationCursors(string namingContext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namingContext);
        return this._drsConnection.GetReplicationCursors(namingContext);
    }

    /// <summary>
    /// Retrieves all accounts from the specified domain partition.
    /// </summary>
    /// <param name="domainNamingContext">The distinguished name of the domain partition.</param>
    /// <param name="progress">Optional progress reporter invoked after each replication cycle.</param>
    /// <param name="propertySets">The set of properties to retrieve for each account.</param>
    /// <param name="cancellationToken">Token used to cooperatively cancel the replication between cycles.</param>
    /// <returns>An enumerable collection of directory service accounts.</returns>
    public IEnumerable<DSAccount> GetAccounts(string domainNamingContext, IProgress<ReplicationProgress> progress = null, AccountPropertySets propertySets = AccountPropertySets.All, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainNamingContext);

        if (propertySets.HasFlag(AccountPropertySets.MemberOf))
        {
            return GetAccountsWithGroupMembership(domainNamingContext, progress, propertySets, cancellationToken);
        }

        return ReplicateAllObjects(domainNamingContext, progress, cancellationToken)
            .Select(dsObject => AccountFactory.CreateAccount(dsObject, this.NetBIOSDomainName, _secretDecryptor.Value, _rootKeyResolver, propertySets))
            .Where(account => account != null); // CreateAccount returns null for other object types
    }

    /// <summary>
    /// Replicates the whole partition and computes each object's memberOf by inverting the forward
    /// member links, yielding the accounts with their group membership set.
    /// </summary>
    private IEnumerable<DSAccount> GetAccountsWithGroupMembership(string domainNamingContext, IProgress<ReplicationProgress> progress, AccountPropertySets propertySets, CancellationToken cancellationToken)
    {
        // Buffer the whole partition, because a member's groups are only known once every group has been replicated.
        // Member links are accumulated from every cycle by source GUID, so that large groups split across cycles are not truncated.
        var objects = new List<ReplicaObject>();
        var distinguishedNamesByGuid = new Dictionary<Guid, string>();
        var membershipIndex = new GroupMembershipIndex<Guid>();

        ReplicationCookie currentCookie = new(domainNamingContext);
        ReplicationResult result;
        int processedObjectCount = 0;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();

            result = this._drsConnection.ReplicateAllObjects(currentCookie);

            processedObjectCount += result.Objects.Count;
            progress?.Report(new ReplicationProgress(result.Cookie, processedObjectCount, result.TotalObjectCount));

            foreach (ReplicaObject obj in result.Objects)
            {
                objects.Add(obj);
                distinguishedNamesByGuid[obj.Guid] = obj.DistinguishedName;
            }

            AddMemberLinksToIndex(result.LinkedValues, membershipIndex);

            currentCookie = result.Cookie;
        } while (result.HasMoreData);

        // Compute the group membership of each object and create the accounts.
        foreach (ReplicaObject obj in objects)
        {
            IReadOnlyCollection<Guid> groupGuids = membershipIndex.GetGroups(obj.Guid);
            if (groupGuids.Count > 0)
            {
                var groupDns = new List<string>(groupGuids.Count);
                foreach (Guid groupGuid in groupGuids)
                {
                    if (distinguishedNamesByGuid.TryGetValue(groupGuid, out string groupDn))
                    {
                        groupDns.Add(groupDn);
                    }
                }

                // Sort the group names so that the result is stable, because the index is backed by a hash set.
                groupDns.Sort(StringComparer.OrdinalIgnoreCase);
                obj.SetGroupMembership(groupDns.Count > 0 ? groupDns.ToArray() : null);
            }

            DSAccount account = AccountFactory.CreateAccount(obj, this.NetBIOSDomainName, _secretDecryptor.Value, _rootKeyResolver, propertySets);
            if (account != null)
            {
                yield return account;
            }
        }
    }

    /// <summary>
    /// Adds one replication cycle's member links to the membership index, keyed by source group GUID so
    /// that links arriving in a later cycle than their group object are still recorded.
    /// </summary>
    /// <param name="linkedValues">The linked values from one replication cycle, or <see langword="null"/>.</param>
    /// <param name="membershipIndex">The reverse index to add the member links to.</param>
    private static void AddMemberLinksToIndex(ReplicatedLinkedValueCollection? linkedValues, GroupMembershipIndex<Guid> membershipIndex)
    {
        if (linkedValues == null)
        {
            return;
        }

        foreach (KeyValuePair<Guid, List<ReplicaAttribute>> groupLinks in linkedValues)
        {
            Guid groupGuid = groupLinks.Key;
            foreach (ReplicaAttribute attribute in groupLinks.Value)
            {
                if (attribute.Id != AttributeType.Member)
                {
                    continue;
                }

                foreach (byte[] memberValue in attribute.Values)
                {
                    Guid? memberGuid = TryGetObjectGuid(memberValue);
                    if (memberGuid.HasValue)
                    {
                        membershipIndex.AddMembership(group: groupGuid, member: memberGuid.Value);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Extracts the objectGUID from a replicated linked DN value (a DSNAME structure), returning
    /// <see langword="null"/> if the value is missing or malformed.
    /// </summary>
    private static Guid? TryGetObjectGuid(byte[] dsNameBlob)
    {
        if (dsNameBlob == null || dsNameBlob.Length == 0)
        {
            return null;
        }

        try
        {
            return DSName.Parse(dsNameBlob).ObjectGuid;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Retrieves all directory objects from the specified naming context.
    /// </summary>
    /// <param name="namingContext">Partition to replicate.</param>
    /// <param name="progress">Optional progress reporter invoked after each replication cycle.</param>
    /// <param name="cancellationToken">Token used to cooperatively cancel the replication between cycles.</param>
    /// <returns>An enumerable collection of directory service objects.</returns>
    public IEnumerable<ReplicaObject> ReplicateAllObjects(string namingContext, IProgress<ReplicationProgress> progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namingContext);
        ReplicationCookie currentCookie = new(namingContext);
        ReplicationResult result;
        int processedObjectCount = 0;

        do
        {
            // Check for cancellation between replication cycles (the native DRS call itself is not interruptible).
            cancellationToken.ThrowIfCancellationRequested();

            // Perform one replication cycle
            result = this._drsConnection.ReplicateAllObjects(currentCookie);

            // Report replication progress
            processedObjectCount += result.Objects.Count;
            progress?.Report(new ReplicationProgress(result.Cookie, processedObjectCount, result.TotalObjectCount));

            // Pass-through the returned objects
            foreach (var obj in result.Objects)
            {
                yield return obj;
            }

            // Update the position of the replication cursor
            currentCookie = result.Cookie;
        } while (result.HasMoreData);
    }

    /// <summary>
    /// Retrieves a single account by its object GUID.
    /// </summary>
    /// <param name="objectGuid">The object GUID of the account to retrieve.</param>
    /// <param name="propertySets">The set of properties to retrieve for the account.</param>
    /// <returns>An enumerable collection of directory service accounts.</returns>
    /// <exception cref="DirectoryObjectOperationException">Thrown when the object is not an account.</exception>
    public DSAccount GetAccount(Guid objectGuid, AccountPropertySets propertySets = AccountPropertySets.All)
    {
        ReplicaObject obj = this._drsConnection.ReplicateSingleObject(objectGuid);
        this.LoadGroupMembership(obj, propertySets);
        var account = AccountFactory.CreateAccount(obj, this.NetBIOSDomainName, _secretDecryptor.Value, _rootKeyResolver, propertySets);

        if (account == null)
        {
            // If the target object is not an account, CreateAccount returns null
            throw new DirectoryObjectOperationException("The object is not an account.", objectGuid);
        }

        return account;
    }

    /// <summary>
    /// Resolves a single replicated object's group membership (memberOf) over LDAP and adds it into the
    /// object. GetNCChanges never sends back-links, so a single replicated object has no membership of its
    /// own. So the memberOf back-link is read over LDAP from the same DC instead because the DRSGetMemberships doesnt worked
    /// in my Testing and Wireshark showed ERROR_INVALID_FUNCTION in the response.
    /// The result is the object's direct group memberships - the same list as the "Member Of" tab in AD Users and Computers
    /// (the primary group can be seen the primary group property).
    /// </summary>
    private void LoadGroupMembership(ReplicaObject obj, AccountPropertySets propertySets)
    {
        if (!propertySets.HasFlag(AccountPropertySets.MemberOf) || obj == null || string.IsNullOrEmpty(obj.DistinguishedName))
        {
            return;
        }

        string[] groups = this.ReadMemberOf(obj.DistinguishedName);

        if (groups != null && groups.Length > 0)
        {
            Array.Sort(groups, StringComparer.OrdinalIgnoreCase);
            obj.SetGroupMembership(groups);
        }
    }

    /// <summary>
    /// Reads the multi-valued memberOf attribute of a single object over LDAP, transparently handling AD's
    /// range retrieval for objects that are members of more than the server's MaxValRange (1500 by default).
    /// </summary>
    /// <param name="distinguishedName">The distinguished name of the object to read.</param>
    /// <returns>The distinguished names of the groups the object is a direct member of.</returns>
    private string[] ReadMemberOf(string distinguishedName)
    {
        const string attributeName = "memberOf";
        var groups = new List<string>();
        var connection = this._ldapConnection.Value;

        // Page through memberOf;range=<start>-* until the server returns a final (asterisk-terminated) range.
        int rangeStart = 0;
        while (true)
        {
            string rangedAttribute = string.Format(CultureInfo.InvariantCulture, "{0};range={1}-*", attributeName, rangeStart);
            var request = new SearchRequest(distinguishedName, "(objectClass=*)", SearchScope.Base, rangedAttribute);
            var response = (SearchResponse)connection.SendRequest(request);

            if (response.Entries.Count == 0)
            {
                break;
            }

            SearchResultEntry entry = response.Entries[0];

            // The server echoes the attribute back with the actual range it returned, e.g. "memberOf;range=0-1499"
            // (more to come) or "memberOf;range=1500-*" (final chunk); when everything fits it may return a
            // plain "memberOf". Find whichever variant came back.
            string returnedName = null;
            foreach (string name in entry.Attributes.AttributeNames)
            {
                if (name.StartsWith(attributeName, StringComparison.OrdinalIgnoreCase))
                {
                    returnedName = name;
                    break;
                }
            }

            if (returnedName == null)
            {
                // The object is a member of no groups.
                break;
            }

            foreach (string groupDistinguishedName in entry.Attributes[returnedName].GetValues(typeof(string)))
            {
                groups.Add(groupDistinguishedName);
            }

            // A plain "memberOf" or a range ending in "-*" is the final chunk.
            int rangeSeparatorIndex = returnedName.IndexOf("range=", StringComparison.OrdinalIgnoreCase);
            if (rangeSeparatorIndex < 0 || returnedName.EndsWith("-*", StringComparison.Ordinal))
            {
                break;
            }

            // Otherwise continue from one past the upper bound of the returned range.
            int upperBoundIndex = returnedName.LastIndexOf('-');
            int upperBound = int.Parse(returnedName.Substring(upperBoundIndex + 1), CultureInfo.InvariantCulture);
            rangeStart = upperBound + 1;
        }

        return groups.ToArray();
    }

    /// <summary>
    /// Opens an LDAP connection to the same domain controller, using the same credentials as the replication
    /// connection. The bind is signed and sealed so that DCs requiring LDAP signing accept it.
    /// </summary>
    private LdapConnection CreateLdapConnection()
    {
        var identifier = new LdapDirectoryIdentifier(this._server);
        var connection = this._credential != null
            ? new LdapConnection(identifier, this._credential, AuthType.Negotiate)
            : new LdapConnection(identifier) { AuthType = AuthType.Negotiate };
        connection.SessionOptions.ProtocolVersion = 3;
        connection.SessionOptions.Signing = true;
        connection.SessionOptions.Sealing = true;
        connection.Bind();
        return connection;
    }

    /// <summary>
    /// Retrieves a single account by its distinguished name.
    /// </summary>
    /// <param name="distinguishedName">The distinguished name of the account to retrieve.</param>
    /// <param name="propertySets">The set of properties to retrieve for the account.</param>
    /// <returns>An enumerable collection of directory service accounts.</returns>
    /// <exception cref="DirectoryObjectOperationException">Thrown when the object is not an account.</exception>
    public DSAccount GetAccount(string distinguishedName, AccountPropertySets propertySets = AccountPropertySets.All)
    {
        ReplicaObject obj = this._drsConnection.ReplicateSingleObject(distinguishedName);
        this.LoadGroupMembership(obj, propertySets);
        return AccountFactory.CreateAccount(obj, this.NetBIOSDomainName, _secretDecryptor.Value, _rootKeyResolver, propertySets) ??
            throw new DirectoryObjectOperationException("The object is not an account.", distinguishedName);
    }

    /// <summary>
    /// Retrieves a single account by its NT account name.
    /// </summary>
    /// <param name="accountName">The NT account name of the account to retrieve.</param>
    /// <param name="propertySets">The set of properties to retrieve for the account.</param>
    /// <returns>An enumerable collection of directory service accounts.</returns>
    public DSAccount GetAccount(NTAccount accountName, AccountPropertySets propertySets = AccountPropertySets.All)
    {
        Guid objectGuid = this._drsConnection.ResolveGuid(accountName);
        return this.GetAccount(objectGuid, propertySets);
    }

    /// <summary>
    /// Retrieves a single account by its security identifier (SID).
    /// </summary>
    /// <param name="sid">The security identifier (SID) of the account to retrieve.</param>
    /// <param name="propertySets">The set of properties to retrieve for the account.</param>
    /// <returns>An enumerable collection of directory service accounts.</returns>
    public DSAccount GetAccount(SecurityIdentifier sid, AccountPropertySets propertySets = AccountPropertySets.All)
    {
        Guid objectGuid = this._drsConnection.ResolveGuid(sid);
        return this.GetAccount(objectGuid, propertySets);
    }

    /// <summary>
    /// Retrieves the KDS root key with the specified identifier.
    /// </summary>
    /// <param name="rootKeyId">The identifier of the KDS root key to retrieve.</param>
    /// <param name="suppressNotFoundException">Whether to suppress the not found exception.</param>
    /// <returns></returns>
    public KdsRootKey? GetKdsRootKey(Guid rootKeyId, bool suppressNotFoundException = false)
    {
        // Derive the full path to the object
        // Example: CN=4dd60361-9394-492a-b11d-51a955f02b06,CN=Master Root Keys,CN=Group Key Distribution Service,CN=Services,CN=Configuration,DC=contoso,DC=com
        string rootKeyDN = KdsRootKey.GetDistinguishedName(rootKeyId, this.ConfigurationNamingContext);

        try
        {
            var rootKeyObject = _drsConnection.ReplicateSingleObject(rootKeyDN);
            return new KdsRootKey(rootKeyObject);
        }
        catch (DirectoryObjectNotFoundException)
        {
            if (suppressNotFoundException)
            {
                return null;
            }
            else
            {
                throw;
            }
        }
    }

    /// <summary>
    /// Retrieves all DPAPI backup keys from the specified domain partition.
    /// </summary>
    /// <param name="domainNamingContext">The distinguished name of the domain partition.</param>
    /// <returns>An enumerable collection of DPAPI backup keys.</returns>
    public IEnumerable<DPAPIBackupKey> GetDPAPIBackupKeys(string domainNamingContext)
    {
        // TODO: Split this function into RSA and Legacy Part so that exception in one of them does not crash the whole process

        // Fetch the legacy pointer first, because there is a higher chance that it is present than the RSA one.
        string legacyPointerDN = DPAPIBackupKey.GetPreferredLegacyKeyPointerDN(domainNamingContext);
        var legacyPointer = this.GetLSASecret(legacyPointerDN);
        yield return legacyPointer;

        string legacyKeyDN = DPAPIBackupKey.GetKeyDN(legacyPointer.KeyId, domainNamingContext);
        var legacyKey = this.GetLSASecret(legacyKeyDN);
        yield return legacyKey;

        string rsaPointerDN = DPAPIBackupKey.GetPreferredRSAKeyPointerDN(domainNamingContext);
        var rsaPointer = this.GetLSASecret(rsaPointerDN);
        yield return rsaPointer;

        string rsaKeyDN = DPAPIBackupKey.GetKeyDN(rsaPointer.KeyId, domainNamingContext);
        var rsaKey = this.GetLSASecret(rsaKeyDN);
        yield return rsaKey;
    }

    /// <summary>
    /// Retrieves a single LSA secret by its distinguished name.
    /// </summary>
    /// <param name="distinguishedName">The distinguished name of the LSA secret.</param>
    /// <returns>The DPAPI backup key.</returns>
    private DPAPIBackupKey GetLSASecret(string distinguishedName)
    {
        var secretObj = this._drsConnection.ReplicateSingleObject(distinguishedName);
        return new DPAPIBackupKey(secretObj, _secretDecryptor.Value);
    }

    /// <summary>
    /// Writes the NGC public key to the specified account.
    /// </summary>
    /// <param name="objectGuid">The GUID of the account to write the key to.</param>
    /// <param name="publicKey">The NGC public key to write.</param>
    public void WriteNgcKey(Guid objectGuid, byte[] publicKey)
    {
        string distinguishedName = this._drsConnection.ResolveDistinguishedName(objectGuid);
        this.WriteNgcKey(distinguishedName, publicKey);
    }

    /// <summary>
    /// Writes the NGC public key to the specified account.
    /// </summary>
    /// <param name="accountName">The name of the account to write the key to.</param>
    /// <param name="publicKey">The NGC public key to write.</param>
    public void WriteNgcKey(NTAccount accountName, byte[] publicKey)
    {
        string distinguishedName = this._drsConnection.ResolveDistinguishedName(accountName);
        this.WriteNgcKey(distinguishedName, publicKey);
    }

    /// <summary>
    /// Writes the NGC public key to the specified account.
    /// </summary>
    /// <param name="sid">The security identifier of the account to write the key to.</param>
    /// <param name="publicKey">The NGC public key to write.</param>
    public void WriteNgcKey(SecurityIdentifier sid, byte[] publicKey)
    {
        string distinguishedName = this._drsConnection.ResolveDistinguishedName(sid);
        this.WriteNgcKey(distinguishedName, publicKey);
    }

    /// <summary>
    /// Writes the NGC public key to the specified account.
    /// </summary>
    /// <param name="accountDN">The distinguished name of the account to write the key to.</param>
    /// <param name="publicKey">The NGC public key to write.</param>
    public void WriteNgcKey(string accountDN, byte[] publicKey)
    {
        this._drsConnection.WriteNgcKey(accountDN, publicKey);
    }

    /// <summary>
    /// Adds the SID history of a source principal to a destination principal through MS-DRSR.
    /// </summary>
    /// <param name="sourceDomain">Name of the source domain (FQDN or NetBIOS).</param>
    /// <param name="sourcePrincipal">Name of the source principal in the source domain. Not used when <paramref name="flags" /> contains <see cref="AddSidHistoryOptions.CheckSecureChannel" />.</param>
    /// <param name="sourceDomainController">Name of the source domain controller (PDC).
    /// Required unless <paramref name="flags"/> contains <see cref="AddSidHistoryOptions.CheckSecureChannel"/> or <see cref="AddSidHistoryOptions.DeleteSourceObject"/>.</param>
    /// <param name="sourceCredential">Credentials for the source domain.</param>
    /// <param name="destinationDomain">Name of the destination domain (FQDN or NetBIOS).</param>
    /// <param name="destinationPrincipal">Name of the destination principal in the destination domain. Not used when <paramref name="flags" /> contains <see cref="AddSidHistoryOptions.CheckSecureChannel" />.</param>
    /// <param name="flags">Behavior flags for the operation.</param>
    public void AddSidHistory(
        string sourceDomain = null,
        string sourcePrincipal = null,
        string sourceDomainController = null,
        NetworkCredential sourceCredential = null,
        string destinationDomain = null,
        string destinationPrincipal = null,
        AddSidHistoryOptions flags = AddSidHistoryOptions.None)
    {
        this._drsConnection.AddSidHistory(
            sourceDomain,
            sourcePrincipal,
            sourceDomainController,
            sourceCredential,
            destinationDomain,
            destinationPrincipal,
            flags);
    }

    /// <summary>
    /// Verifies whether the RPC channel is secure.
    /// </summary>
    public void AddSidHistory()
    {
        this.AddSidHistory(flags: AddSidHistoryOptions.CheckSecureChannel);
    }

    /// <summary>
    /// Adds SID history within the same domain and deletes the source object.
    /// </summary>
    /// <param name="sourcePrincipal">Distinguished name of the source principal.</param>
    /// <param name="destinationPrincipal">Distinguished name of the destination principal.</param>
    /// <param name="sourceDomainController">Name of the source domain controller (PDC).</param>
    public void AddSidHistory(string sourcePrincipal, string destinationPrincipal, string? sourceDomainController = null)
    {
        this.AddSidHistory(
            sourcePrincipal: sourcePrincipal,
            sourceDomainController: sourceDomainController,
            destinationPrincipal: destinationPrincipal,
            flags: AddSidHistoryOptions.DeleteSourceObject);
    }

    /// <summary>
    /// Adds SID history across forests.
    /// </summary>
    /// <param name="sourceDomain">Name of the source domain (FQDN or NetBIOS).</param>
    /// <param name="sourcePrincipal">Name of the source principal in the source domain.</param>
    /// <param name="destinationDomain">Name of the destination domain (FQDN or NetBIOS).</param>
    /// <param name="destinationPrincipal">Name of the destination principal in the destination domain.</param>
    /// <param name="sourceDomainController">Name of the source domain controller (PDC), if specified.</param>
    /// <param name="sourceCredential">Credentials for the source domain, if specified.</param>
    public void AddSidHistory(
        string sourceDomain,
        string sourcePrincipal,
        string destinationDomain,
        string destinationPrincipal,
        string sourceDomainController = null,
        NetworkCredential sourceCredential = null)
    {
        this.AddSidHistory(
            sourceDomain: sourceDomain,
            sourcePrincipal: sourcePrincipal,
            sourceDomainController: sourceDomainController,
            sourceCredential: sourceCredential,
            destinationDomain: destinationDomain,
            destinationPrincipal: destinationPrincipal,
            flags: AddSidHistoryOptions.None);
    }

    /// <summary>
    /// Replicates the entire schema partition.
    /// </summary>
    /// <param name="progress">Optional progress reporter invoked after each replication cycle.</param>
    /// <param name="cancellationToken">Token used to cooperatively cancel the replication between cycles.</param>
    public void FetchFullSchema(IProgress<ReplicationProgress> progress = null, CancellationToken cancellationToken = default)
    {
        if (_isFullSchemaLoaded)
        {
            // Full schema only needs to be replicated once.
            return;
        }

        // Create a blank schema representation
        ReplicationSchema schema = new();

        // Replicate the entire schema partition
        ReplicationCookie currentCookie = new(SchemaNamingContext);
        ReplicationResult result;
        int processedObjectCount = 0;

        do
        {
            // Check for cancellation between replication cycles (the native DRS call itself is not interruptible).
            cancellationToken.ThrowIfCancellationRequested();

            // Perform one replication cycle
            result = this._drsConnection.ReplicateAllObjects(currentCookie);

            // Report replication progress
            processedObjectCount += result.Objects.Count;
            progress?.Report(new ReplicationProgress(result.Cookie, processedObjectCount, result.TotalObjectCount));

            // Merge the prefix tables
            if (result.PrefixTable != null)
            {
                schema.PrefixTable.Add(result.PrefixTable);
            }

            // Try to add the object to the schema if it is an attribute or class definition
            foreach (var schemaObject in result.Objects)
            {
                schema.AddSchemaObject(schemaObject);
            }

            // Update the position of the replication cursor
            currentCookie = result.Cookie;
        } while (result.HasMoreData);

        _drsConnection.UpdateSchemaCache(schema);

        _isFullSchemaLoaded = true;
    }

    /// <summary>
    /// Releases all resources used by the <see cref="DirectoryReplicationClient"/>.
    /// </summary>
    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases the unmanaged resources used by the <see cref="DirectoryReplicationClient"/> and optionally releases the managed resources.
    /// </summary>
    /// <param name="disposing">true to release both managed and unmanaged resources; false to release only unmanaged resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        if (this._drsConnection != null)
        {
            if (this._sessionKeyChangedHandler != null)
            {
                this._drsConnection.SessionKeyChanged -= this._sessionKeyChangedHandler;
                this._sessionKeyChangedHandler = null;
            }

            this._drsConnection.Dispose();
            this._drsConnection = null;
        }

        if (this._rpcBinding != null)
        {
            this._rpcBinding.Dispose();
            this._rpcBinding = null;
        }

        if (this._ldapConnection != null && this._ldapConnection.IsValueCreated)
        {
            this._ldapConnection.Value.Dispose();
        }
    }

    /// <summary>
    /// Loads the domain naming context and NetBIOS domain name of the connected server.
    /// </summary>
    private (string DomainNamingContext, string NetBIOSDomainName) LoadDomainInfo()
    {
        // These is no direct way of retrieving current DC's domain info, so we are using a combination of 3 calls.

        // We first retrieve FSMO roles. The PDC emulator lies in the same domain as the current server.
        var fsmoRoles = _drsConnection.ListRoles();

        // We need the DC object of the PDC Emulator. It is the parent of the NTDS Settings object.
        string pdcEmulator = new DistinguishedName(fsmoRoles.PdcEmulator).Parent.ToString();

        // Get the PDC account object from the domain partition.
        var pdcInfo = _drsConnection.ListInfoForServer(pdcEmulator);
        string pdcAccountDN = pdcInfo.ServerReference;

        // Get the PDC Emulator's domain naming context.
        string domainNamingContext = new DistinguishedName(pdcAccountDN).RootNamingContext.ToString();

        // Get the PDC Emulator's NetBIOS account name and extract the domain part.
        NTAccount pdcAccount = _drsConnection.ResolveAccountName(pdcAccountDN);
        string netBIOSDomainName = pdcAccount.NetBIOSDomainName();

        return (domainNamingContext, netBIOSDomainName);
    }

    #region IKdsRootKeyResolver
    /// <summary>
    /// Gets the KDS root key with the specified identifier.
    /// </summary>
    /// <param name="id">The identifier of the KDS root key.</param>
    /// <returns>The KDS root key, or null if not found.</returns>
    KdsRootKey? IKdsRootKeyResolver.GetKdsRootKey(Guid id) => this.GetKdsRootKey(id, suppressNotFoundException: true);

    /// <summary>
    /// Gets a value indicating whether the resolver supports looking up all root keys.
    /// </summary>
    bool IKdsRootKeyResolver.SupportsLookupAll => false;

    /// <summary>
    /// Gets a value indicating whether the resolver supports looking up root keys by effective time.
    /// </summary>
    bool IKdsRootKeyResolver.SupportsLookupByEffectiveTime => false;

    /// <summary>
    /// Gets the KDS root key that was effective at the specified time.
    /// </summary>
    /// <exception cref="NotSupportedException">Search by effective time is not supported by the MS-DRSR protocol.</exception>
    KdsRootKey? IKdsRootKeyResolver.GetKdsRootKey(DateTime effectiveTime) => throw new NotSupportedException("Search by effective time is not supported by the MS-DRSR protocol.");

    /// <summary>
    /// Gets all KDS root keys.
    /// </summary>
    /// <exception cref="NotSupportedException">Search by class type is not supported by the MS-DRSR protocol.</exception>
    IEnumerable<KdsRootKey> IKdsRootKeyResolver.GetKdsRootKeys() => throw new NotSupportedException("Search by class type is not supported by the MS-DRSR protocol.");

    #endregion IKdsRootKeyResolver
}
