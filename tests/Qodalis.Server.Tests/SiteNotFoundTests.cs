using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The not-found text of a site or form: three cases (a list, no item, no right to read) and one sort order.</summary>
public class SiteNotFoundTests
{
    [Fact]
    public void A_caller_who_may_read_and_has_items_gets_the_list() =>
        Assert.Equal("site not found: x; sites: Alpha (a), Beta (b)", SiteService.NotFoundWithList("site", "x", "sites", [("b", "Beta"), ("a", "Alpha")]));

    [Fact]
    public void A_caller_who_may_read_and_has_no_item_is_told_there_are_none() =>
        Assert.Equal("site not found: x; there are no sites", SiteService.NotFoundWithList("site", "x", "sites", []));

    [Fact]
    public void A_caller_who_may_not_read_gets_nothing_more_than_the_name_they_gave() =>
        Assert.Equal("site not found: x", SiteService.NotFoundWithList("site", "x", "sites", null));

    [Fact]
    public void Sorts_by_name_ordinally_capitals_first_ties_by_id_and_prints_an_entry_without_a_name_as_its_id()
    {
        (string Id, string Name)[] items = [("i3", "alpha"), ("i2", "Zed"), ("i5", "Same"), ("i4", "Same"), ("i1", "Éclair"), ("i0", "")];
        Assert.Equal("site not found: x; sites: i0, Same (i4), Same (i5), Zed (i2), alpha (i3), Éclair (i1)", SiteService.NotFoundWithList("site", "x", "sites", items));
    }
}
