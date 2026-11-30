using System.Text;
using TodoListMcp.Core;

namespace TodoListMcp.Core.Tests;

internal static class TestData
{
    /// <summary>A deterministic clock used across tests.</summary>
    public static readonly IClock Clock = new FixedClock(new DateTime(2026, 6, 17, 9, 30, 0));

    /// <summary>
    /// A small but representative document: a parent with notes and a category, plus two
    /// children — one completed with two assignees, one with a single (attribute) assignee.
    /// Includes a few "unknown" attributes (COLOR, ICONINDEX) to guard round-trip fidelity.
    /// </summary>
    public const string SampleXml =
        """
        <?xml version="1.0" encoding="utf-16"?>
        <TODOLIST PROJECTNAME="Test List" NEXTUNIQUEID="4" FILEVERSION="1" FILEFORMAT="12"><TASK ID="1" TITLE="Parent" PRIORITY="5" PERCENTDONE="0" ICONINDEX="10" COLOR="255" POS="0" POSSTRING="1"><COMMENTS>Parent notes</COMMENTS><CATEGORY>Work</CATEGORY><TASK ID="2" TITLE="Child A" PRIORITY="8" PERCENTDONE="100" DONEDATE="45916.50000000" GOODASDONE="1" POS="0" POSSTRING="1.1"><PERSON>Bob</PERSON><PERSON>Jane</PERSON></TASK><TASK ID="3" TITLE="Child B" PRIORITY="2" PERCENTDONE="0" ALLOCATEDTO="Mary" DUEDATE="45916.79166667" DUEDATESTRING="16/9/2025" POS="1" POSSTRING="1.2"/></TASK></TODOLIST>
        """;

    public static TodoListDocument Sample() => TodoListDocument.Parse(SampleXml, Clock);

    public static string SampleFilePath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Introduction.tdl");
        Assert.True(File.Exists(path), $"Sample fixture not found at {path}");
        return path;
    }

    /// <summary>
    /// A real ToDoList 9.1 export with one task per comment format (plain/rich/spreadsheet/HTML/
    /// markdown), task IDs 26-30. Used to exercise comment-format reading and the overwrite guard
    /// against genuine COMMENTSTYPE/CUSTOMCOMMENTS payloads.
    /// </summary>
    public static string MultiCommentFormatFilePath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Introduction-MultipleCommentFormats.tdl");
        Assert.True(File.Exists(path), $"Multi-format fixture not found at {path}");
        return path;
    }

    /// <summary>
    /// A real ToDoList 9.1 (APPVER 9.1.999.1) export authored via the app's recurrence UI, with one
    /// task per recurrence pattern under a "Recurrence Tasks" parent (ID 26). Used to validate the
    /// recurrence decoder against genuine on-disk encodings rather than hand-written XML.
    /// </summary>
    public static string RecurrenceFilePath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Introduction-Recurrence.tdl");
        Assert.True(File.Exists(path), $"Recurrence fixture not found at {path}");
        return path;
    }

    /// <summary>
    /// A real ToDoList 9.2 (APPVER 9.2.13.0) save carrying one custom-field value per data type on
    /// task 1, with the definitions and one of the time periods authored in the app itself. Used to
    /// check the write encodings against what ToDoList actually writes rather than against a reading
    /// of its source — see docs/custom-field-format-smoke-test.md.
    /// </summary>
    public static string CustomFieldFilePath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "CustomFields-ToDoList92.tdl");
        Assert.True(File.Exists(path), $"Custom-field fixture not found at {path}");
        return path;
    }

    /// <summary>
    /// A real ToDoList 9.2 save carrying two auto lists whose LISTDATA has accumulated values, so the
    /// tab separating a list's declared items from its collected ones appears as the app writes it —
    /// literally, which attribute-value normalisation would turn into a space. Kept separate from
    /// <see cref="CustomFieldFilePath"/> so that fixture's hand-authored time period stays intact.
    /// </summary>
    public static string AutoListFilePath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "CustomFields-AutoList-ToDoList92.tdl");
        Assert.True(File.Exists(path), $"Auto-list fixture not found at {path}");
        return path;
    }

    /// <summary>
    /// Asserts a fixture really was written by ToDoList rather than regenerated through this server.
    /// Both custom-field fixtures are only worth having while they hold the literal tabs and newlines
    /// the app writes — our own writer turns every one of those into a character reference, which
    /// parses cleanly and would leave the assertions that depend on them passing against a file that
    /// tested nothing. Shared so that a spelling learned about here reaches every fixture at once.
    /// </summary>
    public static void AssertAppAuthored(string path)
    {
        var raw = File.ReadAllText(path, Encoding.Unicode);

        Assert.Contains("APPVER=\"9.2", raw);
        foreach (var reference in new[] { "&#9;", "&#x9;", "&#10;", "&#xA;", "&#13;", "&#xD;" })
        {
            Assert.DoesNotContain(reference, raw);
        }
    }
}
