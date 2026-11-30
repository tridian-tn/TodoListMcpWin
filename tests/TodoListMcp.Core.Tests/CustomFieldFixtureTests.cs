using System.Globalization;
using TodoListMcp.Core;
using TodoListMcp.Core.Model;

namespace TodoListMcp.Core.Tests;

/// <summary>
/// Checks the custom-field write encodings against a tasklist ToDoList 9.2 saved itself, rather than
/// against a reading of its source. Every other test in the suite asserts the expected on-disk string
/// from the C++ we read; if that reading were wrong they'd all still pass while every value this
/// server writes differed from the app's. These tests take the app's own output as the expectation,
/// so the next format change fails here instead of going unnoticed.
///
/// How the fixture was made, and how to remake it, is in docs/custom-field-format-smoke-test.md.
/// </summary>
public class CustomFieldFixtureTests
{
    private const int TaskId = 1;

    private static TodoListDocument Fixture() => TodoListDocument.Load(TestData.CustomFieldFilePath());

    private static string? StoredValue(TodoListDocument doc, string id) =>
        doc.GetTask(TaskId)!.CustomFields.FirstOrDefault(f => f.Id == id)?.Value;

    [Fact]
    public void The_fixture_really_was_saved_by_the_app()
    {
        // The whole point of this file is that the expectations come from ToDoList, so guard against
        // it being quietly replaced by something this server wrote: the app stamps its own version
        // into APPVER on save, and this server never writes the VALUEDISPLAY mirror.
        var raw = File.ReadAllText(TestData.CustomFieldFilePath(), System.Text.Encoding.Unicode);

        Assert.Contains("APPVER=\"9.2", raw);
        Assert.Contains("VALUEDISPLAY=\"01/12/2026 14:30\"", raw);

        // It also only guards the original bug while its multi-value attributes hold *literal*
        // newlines. Re-serialising it through this server turns those into &#xA; references, which
        // parse cleanly — so every assertion in this file would keep passing while testing nothing.
        // APPVER and VALUEDISPLAY both survive that round trip, so they can't catch it; this can.
        Assert.DoesNotContain("&#xA;", raw);
        Assert.Matches("LISTDATA=\"[^\"]*\r?\n", raw);
    }

    [Theory]
    [InlineData("SDATE", "2026-12-01T14:30")]
    [InlineData("SEFFD", "2.5 days")]
    [InlineData("SEFFH", "3h")]
    [InlineData("SBOOL", "true")]
    [InlineData("SINT", "007")]
    [InlineData("SDBL", "3.5")]
    [InlineData("SFRAC", "3/4")]
    [InlineData("STEXT", "plain text")]
    [InlineData("SSTAGE", "alpha")]
    public void Writing_a_natural_value_reproduces_what_the_app_has_on_disk(string id, string natural)
    {
        // The expectation is read out of the fixture rather than written here, so this can't drift
        // from the app's own output.
        var doc = Fixture();
        var fromApp = StoredValue(doc, id);
        Assert.NotNull(fromApp);

        doc.UpdateTask(TaskId, new UpdateTaskRequest
        {
            CustomFields = new[] { new CustomFieldSet { Id = id, Value = natural } },
        });

        Assert.Equal(fromApp, StoredValue(doc, id));
    }

    [Fact]
    public void A_multi_select_matches_the_app_item_for_item_though_not_byte_for_byte()
    {
        // The one value where our bytes legitimately differ from the app's. ToDoList's own separator
        // is a bare LF (NEWLINE in TDCCustomAttribData.cpp) and that's what we write, but its
        // serialiser emits CRLF into the attribute — so the stored strings differ by a carriage
        // return while the items are identical. Compared item-wise rather than normalising either
        // side, so a change to the separator itself would still be caught.
        var doc = Fixture();
        var fromApp = StoredValue(doc, "STAGS");
        Assert.Equal("red\r\nblue", fromApp);

        doc.UpdateTask(TaskId, new UpdateTaskRequest
        {
            CustomFields = new[] { new CustomFieldSet { Id = "STAGS", Value = "RED\nBlue\nred" } },
        });

        Assert.Equal("red\nblue", StoredValue(doc, "STAGS"));
        Assert.Equal(
            fromApp!.Split('\n').Select(i => i.TrimEnd('\r')),
            StoredValue(doc, "STAGS")!.Split('\n'));
    }

    [Fact]
    public void A_zoned_date_matches_the_app_when_the_machine_is_on_utc()
    {
        // Deliberately not in the theory above: a zoned value converts to local time, so the serial
        // the app recorded only matches ours on a machine at the same offset as the one that saved
        // the fixture (GMT, which is UTC+0 in December). The timezone-independent assertion — that a
        // Z value and its +01:00 equivalent agree — lives in CustomFieldCoercionTests.
        if (TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 1)) != TimeSpan.Zero) return;

        var doc = Fixture();
        var fromApp = StoredValue(doc, "SZONED");

        doc.UpdateTask(TaskId, new UpdateTaskRequest
        {
            CustomFields = new[] { new CustomFieldSet { Id = "SZONED", Value = "2026-12-01T14:30:00Z" } },
        });

        Assert.Equal(fromApp, StoredValue(doc, "SZONED"));
    }

    [Fact]
    public void A_time_period_the_app_authored_itself_uses_a_space_where_we_use_a_colon()
    {
        // SEFF is the one value in the fixture typed into ToDoList's own editor. It writes the amount,
        // a space, then the unit letter; TDCCADATA::Set writes a colon. Both read back the same way
        // because GetTimeUnits takes only the last character, which is why the app rendered our
        // colon form (SEFFD, SEFFH above) without complaint.
        var fromApp = StoredValue(Fixture(), "SEFF");
        Assert.Equal("1.000000 H", fromApp);

        var doc = Fixture();
        doc.UpdateTask(TaskId, new UpdateTaskRequest
        {
            CustomFields = new[] { new CustomFieldSet { Id = "SEFF", Value = "1h" } },
        });
        Assert.Equal("1.000000:H", StoredValue(doc, "SEFF"));
    }

    [Fact]
    public void The_app_rendered_every_value_it_read_from_us()
    {
        // VALUEDISPLAY is ToDoList's own rendering of what it parsed, so a non-empty one on each
        // field is the app confirming it understood the value. An empty one means it didn't: that's
        // what a time period with a lowercase unit letter produces, since IsValidUnits is
        // case-sensitive and FormatTimePeriod returns "" for anything it rejects.
        var raw = File.ReadAllText(TestData.CustomFieldFilePath(), System.Text.Encoding.Unicode);

        foreach (var (id, display) in new[]
        {
            ("SEFFD", "2.50 D"),
            ("SEFFH", "3.00 H"),
            ("SINT", "7"),
            ("SDBL", "3.50"),
            ("SFRAC", "0.75"),
            ("SSTAGE", "Alpha"),
            ("STAGS", "red, blue"),
        })
        {
            Assert.Contains($"ID=\"{id}\" VALUE=", raw);
            Assert.Contains($"VALUEDISPLAY=\"{display}\"", raw);
        }
    }

    [Fact]
    public void Every_value_survives_a_save_and_reload_from_disk()
    {
        // The rest of this file inspects the in-memory document. This covers the disk round trip,
        // where the writer re-encodes the app's literal newlines as character references: they have
        // to read back as the same characters and the same items, or a save of one unrelated field
        // would quietly flatten every multi-value field on the task.
        var doc = Fixture();
        var before = doc.GetTask(TaskId)!.CustomFields.ToDictionary(f => f.Id, f => f.Value);
        Assert.Equal("red\r\nblue", before["STAGS"]);   // the app's CRLF, as loaded

        doc.UpdateTask(TaskId, new UpdateTaskRequest { Priority = 7 });

        var path = Path.Combine(Path.GetTempPath(), $"tdl-fixture-roundtrip-{Guid.NewGuid():N}.tdl");
        try
        {
            doc.SaveAs(path);
            var reloaded = TodoListDocument.Load(path);
            var after = reloaded.GetTask(TaskId)!.CustomFields.ToDictionary(f => f.Id, f => f.Value);

            // Every raw value, character for character — the CRLF included, since nothing loaded is
            // rewritten and the writer's references decode back to exactly what they encoded.
            Assert.Equal(before, after);

            // And they still split into items on the way back out.
            Assert.Equal(
                new[] { "red", "blue" },
                reloaded.GetTask(TaskId)!.CustomFields.Single(f => f.Id == "STAGS").Values);

            var defs = reloaded.GetCustomAttributeDefinitions().ToDictionary(d => d.Id);
            Assert.Equal(new[] { "red", "green", "blue" }, defs["STAGS"].ListItems);
            Assert.Equal(new[] { "Alpha", "Beta" }, defs["SSTAGE"].ListItems);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_definitions_read_back_with_the_types_they_were_given()
    {
        var defs = Fixture().GetCustomAttributeDefinitions().ToDictionary(d => d.Id);

        Assert.Equal(CustomFieldDataType.Date, defs["SDATE"].DataType);
        Assert.Equal(CustomFieldDataType.TimePeriod, defs["SEFFH"].DataType);
        Assert.Equal(CustomFieldDataType.Bool, defs["SBOOL"].DataType);
        Assert.Equal(CustomFieldDataType.Integer, defs["SINT"].DataType);
        Assert.Equal(CustomFieldDataType.Double, defs["SDBL"].DataType);
        Assert.Equal(CustomFieldDataType.Fraction, defs["SFRAC"].DataType);
        Assert.Equal(CustomFieldDataType.String, defs["STEXT"].DataType);

        Assert.Equal(CustomFieldListType.Fixed, defs["SSTAGE"].ListType);
        Assert.Equal(new[] { "Alpha", "Beta" }, defs["SSTAGE"].ListItems);
        Assert.Equal(CustomFieldListType.FixedMulti, defs["STAGS"].ListType);
        Assert.Equal(new[] { "red", "green", "blue" }, defs["STAGS"].ListItems);
    }
}
