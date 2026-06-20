namespace DSInternals.Common.Data;

/// <summary>
/// An in-memory reverse index that maps each member to the set of groups it directly belongs to.
/// </summary>
/// <typeparam name="TKey">
/// The type used to identify objects. Distinguished Name Tags (<c>DNTag</c>) are used when reading
/// from an offline database, while object GUIDs are used when reading through replication.
/// </typeparam>
public sealed class GroupMembershipIndex<TKey>
{
    /// <summary>
    /// Maps a member key to the distinct set of group keys it is a direct member of.
    /// </summary>
    private readonly Dictionary<TKey, HashSet<TKey>> _memberToGroups;

    /// <summary>
    /// The comparer used both for member keys and for the group keys within each member's set.
    /// </summary>
    private readonly IEqualityComparer<TKey> _comparer;

    /// <summary>
    /// Initializes a new instance of the <see cref="GroupMembershipIndex{TKey}"/> class using the
    /// default equality comparer for <typeparamref name="TKey"/>.
    /// </summary>
    public GroupMembershipIndex() : this(EqualityComparer<TKey>.Default)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GroupMembershipIndex{TKey}"/> class.
    /// </summary>
    /// <param name="comparer">
    /// The equality comparer used to compare keys. Callers keying by distinguished name should pass a
    /// case-insensitive comparer, because distinguished names are case-insensitive in AD.
    /// </param>
    /// <exception cref="ArgumentNullException">The <paramref name="comparer"/> parameter is <see langword="null"/>.</exception>
    public GroupMembershipIndex(IEqualityComparer<TKey> comparer)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        _comparer = comparer;
        _memberToGroups = new Dictionary<TKey, HashSet<TKey>>(comparer);
    }

    /// <summary>
    /// Gets the number of distinct members that have at least one group membership.
    /// </summary>
    public int MemberCount => _memberToGroups.Count;

    /// <summary>
    /// Records that <paramref name="member"/> is a direct member of <paramref name="group"/>.
    /// </summary>
    /// <param name="group">The group that contains the member (the forward-link owner).</param>
    /// <param name="member">The member contained in the group (the back-link target).</param>
    /// <exception cref="ArgumentNullException">
    /// The <paramref name="group"/> or <paramref name="member"/> parameter is <see langword="null"/>.
    /// </exception>
    public void AddMembership(TKey group, TKey member)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(member);

        if (!_memberToGroups.TryGetValue(member, out HashSet<TKey> groups))
        {
            groups = new HashSet<TKey>(_comparer);
            _memberToGroups.Add(member, groups);
        }

        groups.Add(group);
    }

    /// <summary>
    /// Gets the distinct set of groups that <paramref name="member"/> is a direct member of.
    /// </summary>
    /// <param name="member">The member whose group memberships are requested.</param>
    /// <returns>
    /// The groups the member directly belongs to, or an empty collection if the member has no recorded
    /// memberships. The returned collection is never <see langword="null"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">The <paramref name="member"/> parameter is <see langword="null"/>.</exception>
    public IReadOnlyCollection<TKey> GetGroups(TKey member)
    {
        ArgumentNullException.ThrowIfNull(member);

        return _memberToGroups.TryGetValue(member, out HashSet<TKey> groups)
            ? groups
            : (IReadOnlyCollection<TKey>)Array.Empty<TKey>();
    }

    /// <summary>
    /// Determines whether the specified member has any recorded group membership.
    /// </summary>
    /// <param name="member">The member to look up.</param>
    /// <returns><see langword="true"/> if the member belongs to at least one group; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">The <paramref name="member"/> parameter is <see langword="null"/>.</exception>
    public bool ContainsMember(TKey member)
    {
        ArgumentNullException.ThrowIfNull(member);
        return _memberToGroups.ContainsKey(member);
    }
}
