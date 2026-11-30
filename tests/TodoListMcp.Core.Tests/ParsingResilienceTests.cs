using TodoListMcp.Core;

namespace TodoListMcp.Core.Tests;

/// <summary>
/// Guards the reader against the quirkier inputs a real .tdl can contain: legacy attribute-form
/// notes, rich-text overrides, unparseable/out-of-range dates, and the "-2 = unset" scale sentinel.
/// </summary>
public class ParsingResilienceTests
{
    private static TodoListDocument Parse(string taskAttributesAndChildren) =>
        TodoListDocument.Parse(
            $"""
            <?xml version="1.0" encoding="utf-16"?>
            <TODOLIST PROJECTNAME="P" NEXTUNIQUEID="2"><TASK ID="1" {taskAttributesAndChildren}</TASK></TODOLIST>
            """,
            TestData.Clock);

    [Fact]
    public void A_literal_newline_inside_an_attribute_separates_items_rather_than_becoming_a_space()
    {
        // ToDoList writes multi-value custom data as a literal newline inside the attribute and uses
        // no character references at all. A normalising XML parser is obliged to replace that newline
        // with a space, which silently runs the items together — so the reader turns normalisation
        // off. Written here with real newlines in the source, not &#10;, because the character
        // reference is the case that always worked.
        var doc = TodoListDocument.Parse(
            "<?xml version=\"1.0\" encoding=\"utf-16\"?>\n"
            + "<TODOLIST PROJECTNAME=\"P\" NEXTUNIQUEID=\"2\">"
            + "<CUSTOMATTRIBDEF ID=\"TAGS\" TYPE=\"1024\" ENABLED=\"1\" LISTDATA=\"red\r\ngreen\nblue\"/>"
            + "<TASK ID=\"1\" TITLE=\"t\"><CUSTOMATTRIB ID=\"TAGS\" VALUE=\"red\r\nblue\"/></TASK>"
            + "</TODOLIST>",
            TestData.Clock);

        // CRLF and a bare LF both separate, and neither leaves a stray carriage return behind.
        Assert.Equal(new[] { "red", "green", "blue" }, doc.GetCustomAttributeDefinitions().Single().ListItems);
        Assert.Equal(new[] { "red", "blue" }, doc.GetTask(1)!.CustomFields.Single().Values);
    }

    [Fact]
    public void A_literal_tab_in_listdata_still_separates_declared_from_auto_collected_items()
    {
        // LISTDATA holds a list's declared items, then a tab, then the values the app has collected
        // into it. ToDoList writes that tab literally, and attribute-value normalisation turns a
        // literal tab into a space just as it does a newline — which would have merged the two halves
        // into one run-together item. Written with a real tab and real CRLFs here; the existing
        // coverage used &#9; and &#10;, which are the forms that always worked.
        var doc = TodoListDocument.Parse(
            "<?xml version=\"1.0\" encoding=\"utf-16\"?>"
            + "<TODOLIST PROJECTNAME=\"P\" NEXTUNIQUEID=\"2\">"
            + "<CUSTOMATTRIBDEF ID=\"FREE\" TYPE=\"768\" ENABLED=\"1\" LISTDATA=\"one\r\ntwo\tthree\r\nfour\"/>"
            + "<TASK ID=\"1\" TITLE=\"t\"/></TODOLIST>",
            TestData.Clock);

        // Both halves surface in order, with neither the tab nor a carriage return riding along.
        Assert.Equal(
            new[] { "one", "two", "three", "four" },
            doc.GetCustomAttributeDefinitions().Single().ListItems);
    }

    [Fact]
    public void An_auto_list_with_nothing_declared_still_yields_its_collected_values()
    {
        // The likely state of an auto list created empty in ToDoList and typed into since: nothing
        // before the tab, everything after it. The empty half has to contribute no items rather than
        // a leading blank one.
        var doc = TodoListDocument.Parse(
            "<?xml version=\"1.0\" encoding=\"utf-16\"?>"
            + "<TODOLIST PROJECTNAME=\"P\" NEXTUNIQUEID=\"2\">"
            + "<CUSTOMATTRIBDEF ID=\"FREE\" TYPE=\"256\" ENABLED=\"1\" LISTDATA=\"\tone\r\ntwo\"/>"
            + "<TASK ID=\"1\" TITLE=\"t\"/></TODOLIST>",
            TestData.Clock);

        Assert.Equal(new[] { "one", "two" }, doc.GetCustomAttributeDefinitions().Single().ListItems);
    }

    [Fact]
    public void Only_the_first_tab_in_listdata_divides_declared_from_collected()
    {
        // ToDoList writes one tab, so a second is malformed input rather than a case to support. The
        // first wins and the rest stays inside its item, which at least keeps the declared half
        // intact; recorded so a future change to the split has something to contradict it.
        var doc = TodoListDocument.Parse(
            "<?xml version=\"1.0\" encoding=\"utf-16\"?>"
            + "<TODOLIST PROJECTNAME=\"P\" NEXTUNIQUEID=\"2\">"
            + "<CUSTOMATTRIBDEF ID=\"FREE\" TYPE=\"256\" ENABLED=\"1\" LISTDATA=\"a\tb\tc\"/>"
            + "<TASK ID=\"1\" TITLE=\"t\"/></TODOLIST>",
            TestData.Clock);

        Assert.Equal(new[] { "a", "b\tc" }, doc.GetCustomAttributeDefinitions().Single().ListItems);
    }

    [Fact]
    public void A_character_reference_carriage_return_survives_an_unrelated_save()
    {
        // A CR written as &#xD; is exempt from XML end-of-line handling, so it means a carriage
        // return and nothing else. Nothing loaded is folded for that reason: a CR may belong to the
        // value, and an unrelated save would commit the rewrite.
        //
        // Asserted on an attribute rather than on element text because the writer entitizes CR and
        // LF separately there (&#xD; / &#xA;), so a fold shows up as the &#xD; vanishing. In text the
        // writer emits NewLineChars for any line break, so a folded LF and an intact CRLF serialise
        // identically and the test couldn't tell them apart.
        var doc = TodoListDocument.Parse(
            "<?xml version=\"1.0\" encoding=\"utf-16\"?>"
            + "<TODOLIST PROJECTNAME=\"P\" NEXTUNIQUEID=\"2\">"
            + "<CUSTOMATTRIBDEF ID=\"NOTE\" TYPE=\"0\" ENABLED=\"1\"/>"
            + "<TASK ID=\"1\" TITLE=\"t\"><CUSTOMATTRIB ID=\"NOTE\" VALUE=\"a&#xD;&#xA;b\"/></TASK>"
            + "</TODOLIST>",
            TestData.Clock);

        doc.UpdateTask(1, new TodoListMcp.Core.Model.UpdateTaskRequest { Priority = 5 });

        Assert.Contains("VALUE=\"a&#xD;&#xA;b\"", doc.ToXmlString());
    }

    [Fact]
    public void A_crlf_in_comments_still_arrives_as_a_plain_newline()
    {
        // Turning attribute normalisation off also turns off end-of-line folding, so the reader folds
        // CRLF itself. Without that, every comment read from a real file would carry CR characters
        // that were never there before.
        var doc = Parse("TITLE=\"t\"><COMMENTS>line one\r\nline two</COMMENTS>");

        Assert.Equal("line one\nline two", doc.GetTask(1)!.Comments);
    }

    [Fact]
    public void Legacy_comments_attribute_is_read_when_no_child_element()
    {
        var doc = Parse("""TITLE="T" COMMENTS="attribute notes">""");
        Assert.Equal("attribute notes", doc.GetTask(1)!.Comments);
    }

    [Fact]
    public void Overwriting_rich_comments_is_refused_without_opt_in_then_normalises_with_it()
    {
        // A task carrying both the legacy COMMENTS attribute and a CUSTOMCOMMENTS rich-text override.
        var doc = Parse("""TITLE="T" COMMENTS="old"><CUSTOMCOMMENTS>{\rtf}</CUSTOMCOMMENTS>""");

        // Without opt-in the rich payload is protected, not silently flattened.
        Assert.Throws<FormattedCommentsException>(() => doc.UpdateTask(1, new() { Comments = "clean text" }));
        Assert.Contains("CUSTOMCOMMENTS", doc.ToXmlString());

        // With opt-in it collapses to a single plain <COMMENTS> element.
        doc.UpdateTask(1, new() { Comments = "clean text", ReplaceFormattedComments = true });

        Assert.Equal("clean text", doc.GetTask(1)!.Comments);
        var xml = doc.ToXmlString();
        Assert.Contains("<COMMENTS>clean text</COMMENTS>", xml);
        Assert.DoesNotContain("COMMENTS=\"old\"", xml);   // legacy attribute dropped
        Assert.DoesNotContain("CUSTOMCOMMENTS", xml);     // rich-text override removed
    }

    [Theory]
    [InlineData("notadate")]   // unparseable
    [InlineData("0")]          // ToDoList's "no date"
    [InlineData("-5")]         // negative serial
    [InlineData("999999999")]  // out of OLE-automation range
    public void Unparseable_or_out_of_range_dates_decode_to_null(string serial)
    {
        var doc = Parse($"""TITLE="T" DUEDATE="{serial}">""");
        Assert.Null(doc.GetTask(1)!.DueDate);   // no throw, just "unset"
    }

    [Fact]
    public void Negative_scale_sentinel_reads_as_null_priority_and_risk()
    {
        // ToDoList writes -2 for "no priority / no risk"; that must surface as null, not -2.
        var doc = Parse("""TITLE="T" PRIORITY="-2" RISK="-2">""");
        var t = doc.GetTask(1)!;
        Assert.Null(t.Priority);
        Assert.Null(t.Risk);
    }
}
