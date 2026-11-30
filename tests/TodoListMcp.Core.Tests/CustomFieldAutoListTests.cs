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
    // Loaded per call on purpose: one test here mutates its document, and a shared instance would
    // carry that into the others.
    private static TodoListDocument Fixture() => TodoListDocument.Load(TestData.AutoListFilePath());

    private static CustomAttributeDefinition Def(string id) =>
        Fixture().GetCustomAttributeDefinitions().Single(d => d.Id == id);

    [Fact]
    public void The_fixture_holds_a_literal_tab_as_the_app_wrote_it()
    {
        TestData.AssertAppAuthored(TestData.AutoListFilePath());

        // And the tab is inside a LISTDATA attribute, which is the whole point of this asset. A bare
        // search for a tab would also be satisfied by one in the sample's own task data, leaving the
        // assertions below passing on a file that had lost the thing they rely on.
        var raw = File.ReadAllText(TestData.AutoListFilePath(), Encoding.Unicode);

        Assert.Matches("LISTDATA=\"[^\"]*\t", raw);
    }

    [Fact]
    public void Declared_values_come_first_then_whatever_the_app_collected()
    {
        // Asserted structurally rather than by listing the collected values. Those depend on what was
        // typed into the app when the fixture was made, so requiring them exactly would make the
        // asset impossible to regenerate from the recipe in the docs. What has to hold is that the
        // declared half parses in order ahead of the collected half — which is what the tab divides.
        var free = Def("AFREE");

        Assert.Equal(CustomFieldListType.Auto, free.ListType);
        Assert.Equal(new[] { "one", "two" }, free.ListItems.Take(2));
        Assert.True(free.ListItems.Count > 2, "the fixture's collected half should not be empty");

        // The one collected value that is reproducible: the harness writes it onto the task, and the
        // app folds it into the list on its own.
        Assert.Contains("typed-by-server", free.ListItems);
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
    public void An_undeclared_value_is_written_through_to_an_auto_list()
    {
        // An auto list has no closed set, so a value it has never seen is stored verbatim. Written
        // here rather than read off the fixture: the value sitting on AFREE was authored in the app,
        // so asserting it would prove nothing about this server's write path.
        var doc = Fixture();
        doc.UpdateTask(1, new UpdateTaskRequest
        {
            CustomFields = new[] { new CustomFieldSet { Id = "AFREE", Value = "never-seen-before" } },
        });

        Assert.Equal("never-seen-before", doc.GetTask(1)!.CustomFields.Single(f => f.Id == "AFREE").Value);
    }

    [Fact]
    public void The_app_preserved_the_multi_value_this_server_wrote()
    {
        // ALOOSE's value came from the harness and survived ToDoList's save. The app re-serialised
        // the separator as CRLF here, where it has been seen writing a bare LF elsewhere — so the
        // items, not the raw separator, are the stable claim. Both forms have to split the same way,
        // which is why the reader drops the carriage return at the split rather than rewriting values.
        var loose = Fixture().GetTask(1)!.CustomFields.Single(f => f.Id == "ALOOSE");

        Assert.Equal("blue\r\nyellow", loose.Value);
        Assert.Equal(new[] { "blue", "yellow" }, loose.Values);
    }
}
