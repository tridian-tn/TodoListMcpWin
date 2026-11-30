using System.Text;
using TodoListMcp.Core;
using TodoListMcp.Core.Model;

namespace TodoListMcp.Core.Tests;

/// <summary>
/// Covers the auto-list half of LISTDATA against a tasklist ToDoList 9.2 saved itself. An auto list
/// holds its declared values, then a tab, then the values the app has collected into it — and the app
/// writes that tab literally, so attribute-value normalisation used to merge the two halves into one
/// run-together item. The hand-written coverage in CustomFieldsTests uses <c>&amp;#9;</c>, which is
/// the form that always survived, so only a real save exercises this.
///
/// See docs/custom-field-format-smoke-test.md for how the fixture was produced.
/// </summary>
public class CustomFieldAutoListTests
{
    private static TodoListDocument Fixture() => TodoListDocument.Load(TestData.AutoListFilePath());

    private static CustomAttributeDefinition Def(string id) =>
        Fixture().GetCustomAttributeDefinitions().Single(d => d.Id == id);

    [Fact]
    public void The_fixture_holds_a_literal_tab_as_the_app_wrote_it()
    {
        // The whole point of this asset. ToDoList writes no character references at all, so if this
        // file were ever regenerated through this server the tab would become &#9; — which parses
        // cleanly and would leave the assertions below passing against a file testing nothing.
        var raw = File.ReadAllText(TestData.AutoListFilePath(), Encoding.Unicode);

        Assert.Contains("APPVER=\"9.2", raw);
        Assert.Contains('\t', raw);
        Assert.DoesNotContain("&#9;", raw);
        Assert.DoesNotContain("&#x9;", raw);
    }

    [Fact]
    public void Declared_and_collected_values_both_surface_in_order()
    {
        // Declared first, then everything the app has accumulated, which here includes a value this
        // server wrote onto the task — the app folded it into the list on its own.
        var free = Def("AFREE");

        Assert.Equal(CustomFieldListType.Auto, free.ListType);
        Assert.Equal(
            new[] { "one", "two", "one two", "typed by me", "typed-by-me", "typed-by-server" },
            free.ListItems);
    }

    [Fact]
    public void A_trailing_tab_with_nothing_collected_yields_just_the_declared_values()
    {
        // The app writes the separator whether or not anything has been collected, so the half after
        // it is empty. That must contribute no items rather than one blank one.
        var loose = Def("ALOOSE");

        Assert.Equal(CustomFieldListType.AutoMulti, loose.ListType);
        Assert.Equal(new[] { "red", "green" }, loose.ListItems);
    }

    [Fact]
    public void An_auto_lists_value_is_still_stored_as_given()
    {
        // An auto list has no closed set, so a value outside its declared items is written through
        // unchanged — the app then accumulates it, as AFREE above shows.
        var task = Fixture().GetTask(1)!;

        Assert.Equal("typed-by-me", task.CustomFields.Single(f => f.Id == "AFREE").Value);
        Assert.Equal(new[] { "blue", "yellow" }, task.CustomFields.Single(f => f.Id == "ALOOSE").Values);
    }
}
