using System;
using System.Collections.Generic;
using System.Linq;
using DSInternals.Common.Data;

namespace DSInternals.Common.Test;

[TestClass]
public class GroupMembershipIndexTester
{
    [TestMethod]
    public void GroupMembershipIndex_Empty_ReturnsNoGroups()
    {
        var index = new GroupMembershipIndex<int>();

        Assert.AreEqual(0, index.MemberCount);
        Assert.IsFalse(index.ContainsMember(42));
        Assert.AreEqual(0, index.GetGroups(42).Count);
    }

    [TestMethod]
    public void GroupMembershipIndex_GetGroups_NeverReturnsNull()
    {
        var index = new GroupMembershipIndex<int>();

        // Unknown member must yield an empty (non-null) collection, so callers never NRE.
        Assert.IsNotNull(index.GetGroups(1));
    }

    [TestMethod]
    public void GroupMembershipIndex_SingleMembership_IsResolved()
    {
        var index = new GroupMembershipIndex<int>();
        index.AddMembership(group: 100, member: 5);

        CollectionAssert.AreEquivalent(new[] { 100 }, index.GetGroups(5).ToArray());
        Assert.IsTrue(index.ContainsMember(5));
        Assert.AreEqual(1, index.MemberCount);
    }

    [TestMethod]
    public void GroupMembershipIndex_MemberInMultipleGroups_ReturnsAllGroups()
    {
        var index = new GroupMembershipIndex<int>();
        index.AddMembership(group: 100, member: 5);
        index.AddMembership(group: 200, member: 5);
        index.AddMembership(group: 300, member: 5);

        CollectionAssert.AreEquivalent(new[] { 100, 200, 300 }, index.GetGroups(5).ToArray());
        Assert.AreEqual(1, index.MemberCount, "There is still only a single distinct member.");
    }

    [TestMethod]
    public void GroupMembershipIndex_DuplicateMembership_IsDeduplicated()
    {
        var index = new GroupMembershipIndex<int>();
        index.AddMembership(group: 100, member: 5);
        index.AddMembership(group: 100, member: 5);
        index.AddMembership(group: 100, member: 5);

        // The same group must not appear more than once for the same member.
        Assert.AreEqual(1, index.GetGroups(5).Count);
        CollectionAssert.AreEquivalent(new[] { 100 }, index.GetGroups(5).ToArray());
    }

    [TestMethod]
    public void GroupMembershipIndex_MultipleMembers_AreIndependent()
    {
        var index = new GroupMembershipIndex<int>();
        index.AddMembership(group: 100, member: 5);
        index.AddMembership(group: 100, member: 6);
        index.AddMembership(group: 200, member: 6);

        CollectionAssert.AreEquivalent(new[] { 100 }, index.GetGroups(5).ToArray());
        CollectionAssert.AreEquivalent(new[] { 100, 200 }, index.GetGroups(6).ToArray());
        Assert.AreEqual(2, index.MemberCount);
    }

    [TestMethod]
    public void GroupMembershipIndex_UnknownMember_ReturnsEmpty()
    {
        var index = new GroupMembershipIndex<int>();
        index.AddMembership(group: 100, member: 5);

        Assert.AreEqual(0, index.GetGroups(999).Count);
        Assert.IsFalse(index.ContainsMember(999));
    }

    [TestMethod]
    public void GroupMembershipIndex_NestedGroups_AreSupported()
    {
        // A group can be a member of another group; the index makes no distinction between
        // user-members and group-members, both are just keys.
        var index = new GroupMembershipIndex<int>();
        index.AddMembership(group: 10 /* parent group */, member: 20 /* child group */);
        index.AddMembership(group: 20 /* child group */, member: 30 /* user */);

        CollectionAssert.AreEquivalent(new[] { 10 }, index.GetGroups(20).ToArray());
        CollectionAssert.AreEquivalent(new[] { 20 }, index.GetGroups(30).ToArray());
    }

    [TestMethod]
    public void GroupMembershipIndex_GuidKeys_Work()
    {
        // The replication path keys the index by objectGUID.
        var group = Guid.NewGuid();
        var member = Guid.NewGuid();

        var index = new GroupMembershipIndex<Guid>();
        index.AddMembership(group, member);

        CollectionAssert.AreEquivalent(new[] { group }, index.GetGroups(member).ToArray());
        Assert.AreEqual(0, index.GetGroups(Guid.NewGuid()).Count);
    }

    [TestMethod]
    public void GroupMembershipIndex_CustomComparer_IsHonored()
    {
        // Distinguished names are case-insensitive, so a caller may supply an ignore-case comparer.
        var index = new GroupMembershipIndex<string>(StringComparer.OrdinalIgnoreCase);
        index.AddMembership(group: "CN=Admins,DC=contoso,DC=com", member: "CN=Joe,DC=contoso,DC=com");

        // Lookup with different casing must still find the membership.
        var groups = index.GetGroups("cn=joe,dc=contoso,dc=com");
        CollectionAssert.AreEquivalent(new[] { "CN=Admins,DC=contoso,DC=com" }, groups.ToArray());
        Assert.IsTrue(index.ContainsMember("CN=JOE,DC=CONTOSO,DC=COM"));
    }

    [TestMethod]
    public void GroupMembershipIndex_CustomComparer_DeduplicatesGroupsCaseInsensitively()
    {
        var index = new GroupMembershipIndex<string>(StringComparer.OrdinalIgnoreCase);
        index.AddMembership(group: "CN=Admins", member: "CN=Joe");
        index.AddMembership(group: "cn=admins", member: "CN=Joe");

        // The two differently-cased group names must collapse into one.
        Assert.AreEqual(1, index.GetGroups("CN=Joe").Count);
    }

    [TestMethod]
    public void GroupMembershipIndex_DefaultComparer_IsCaseSensitiveForStrings()
    {
        var index = new GroupMembershipIndex<string>();
        index.AddMembership(group: "CN=Admins", member: "CN=Joe");

        // With the default (ordinal) comparer, different casing is a different member.
        Assert.IsFalse(index.ContainsMember("cn=joe"));
        Assert.AreEqual(0, index.GetGroups("cn=joe").Count);
    }

    [TestMethod]
    public void GroupMembershipIndex_NullComparer_Throws()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new GroupMembershipIndex<string>(null));
    }

    [TestMethod]
    public void GroupMembershipIndex_AddMembership_NullGroup_Throws()
    {
        var index = new GroupMembershipIndex<string>();
        Assert.ThrowsExactly<ArgumentNullException>(() => index.AddMembership(group: null, member: "CN=Joe"));
    }

    [TestMethod]
    public void GroupMembershipIndex_AddMembership_NullMember_Throws()
    {
        var index = new GroupMembershipIndex<string>();
        Assert.ThrowsExactly<ArgumentNullException>(() => index.AddMembership(group: "CN=Admins", member: null));
    }

    [TestMethod]
    public void GroupMembershipIndex_GetGroups_NullMember_Throws()
    {
        var index = new GroupMembershipIndex<string>();
        Assert.ThrowsExactly<ArgumentNullException>(() => index.GetGroups(null));
    }

    [TestMethod]
    public void GroupMembershipIndex_ContainsMember_NullMember_Throws()
    {
        var index = new GroupMembershipIndex<string>();
        Assert.ThrowsExactly<ArgumentNullException>(() => index.ContainsMember(null));
    }

    [TestMethod]
    public void GroupMembershipIndex_LargeFanOut_IsConsistent()
    {
        // One popular group with many members, and one member in many groups.
        var index = new GroupMembershipIndex<int>();
        const int memberCount = 5000;
        const int groupCount = 500;

        for (int i = 0; i < memberCount; i++)
        {
            index.AddMembership(group: 1, member: 1000 + i);
        }

        for (int g = 0; g < groupCount; g++)
        {
            index.AddMembership(group: 10000 + g, member: 7);
        }

        Assert.AreEqual(memberCount + 1, index.MemberCount);
        Assert.AreEqual(1, index.GetGroups(1000).Count);
        Assert.AreEqual(groupCount, index.GetGroups(7).Count);
    }
}
