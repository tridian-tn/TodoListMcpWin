# Custom-field format: smoke-testing against ToDoList itself

## Why this exists

The unit tests for custom-field writes are thorough but self-referential: every expected on-disk
string is asserted against a reading of the AbstractSpoon C++ source. If that reading were wrong,
the whole suite would still pass while every value this server wrote differed from what ToDoList
writes. Nothing in the test project could catch it, because none of the sample `.tdl` assets defined
a custom attribute.

So the assets now include a tasklist **saved by ToDoList itself** carrying one value per data type,
and `CustomFieldFixtureTests` compares what the encoders produce against what the app wrote. That
turns "I read the source correctly" from an assumption into a test.

## The encodings

Verified against ToDoList **9.2** (`TDCCustomAttribData.cpp`, `IEnums.h`, `TaskFile.cpp`), and
confirmed end-to-end by the fixture below.

| Data type | Passed to `add_task` / `update_task` | Stored in `VALUE` |
| --- | --- | --- |
| `date` | `2026-12-01T14:30`, a zoned `...T14:30:00Z`, or an OLE serial | OLE serial, six decimals |
| `timePeriod` | `90 mins`, `2.5 days`, `3h`, `2.5:D` | `amount:unitletter`, e.g. `90.000000:I` |
| `bool` | `true` / `false` | `+`, or the field is cleared |
| `integer` | `007` | `7` |
| `double` | `3.5` | `3.500000` |
| `fraction` | `3/4` | `3/4`, as given |
| `string`, `icon`, `fileLink` | anything | verbatim |
| fixed list | any declared value, any casing | the declared value, in the list's casing |
| icon list | the image name, or the raw `image:label` tag | the image name |

Two details that cost time and are easy to trip over again:

- **Numbers inside a custom value use six decimals** (C's `"%lf"`), *not* the eight that the task's
  own date attributes use. They go through different writers: `TDCCADATA::Set` versus `CTaskFile`'s
  date writer.
- **`TDCU_MINS` is `'I'`, not `'M'`** — months is `M`. So `90m` means ninety *months*. The unit
  letters are `I/H/D/K/W/M/Y`.

## Findings from running it

**ToDoList writes literal newlines inside attributes, and that silently destroyed multi-value data
on read.** This is what the fixture found within minutes of existing, and it's the reason the
exercise was worth doing at all. A 9.2 save contains:

```
<CUSTOMATTRIB ID="STAGS" VALUE="red\r\nblue" .../>
<CUSTOMATTRIBDEF ID="SSTAGE" ... LISTDATA="Alpha\r\nBeta"/>
```

No character references anywhere in the file. XML attribute-value normalisation obliges a conforming
parser to replace a literal CR or LF inside an attribute with a **space**, so `XDocument.Load` handed
us `red blue` and `Alpha Beta` — one item each. Every multi-select value and every list's declared
items were being run together, and since the typed-write work validates against those declared
items, it had started *refusing* legitimate values on real files.

No test caught it because every multi-value fixture was either hand-written with `&#10;` or produced
by this server, which writes `&#xA;`. Both are character references and survive normalisation; only
a file ToDoList saved has the literal form. See #61.

**The same applied to the tab in an auto list's LISTDATA.** A list's declared values come first, then
a tab, then the values the app has collected into it. ToDoList writes that tab literally too, so
normalisation turned it into a space and merged the two halves — a normalising parser reduces
`one\r\ntwo\tthree\r\nfour` to `one two three four`, a single run-together item. Confirmed from a 9.2
save: two literal tabs in the file and no character references of any kind.

Two details from that save worth knowing. The app writes the separator **even when nothing has been
collected**, so `LISTDATA="red\ngreen\t"` is normal and the half after the tab has to contribute no
items rather than one blank one. And it accumulates values written *through this server* into the
list on its own — a task value this server wrote turned up in the collected half after the app had
opened and saved the file.

**ToDoList 9.2 reads character references in attributes, so writing them back is safe.** Worth
recording because it's load-bearing and not obvious: the app writes literal newlines and never
references, and it uses its own XML parser rather than MSXML, so nothing about its own output told us
whether it could read the other form. Checked directly — a tasklist round-tripped through this server
(so `VALUE="red&#xD;&#xA;blue"`, `LISTDATA="Alpha&#xD;&#xA;Beta"`) opens in 9.2.13.0 with the
multi-select showing `red, blue` and both dropdowns offering their items individually.

That only covers 9.2.13.0. An older build opening the same file is untested and can't be tested from
here, so if the server ever needs to target one, re-check it.

The reader now loads through `XmlTextReader` with `Normalization = false`. Two traps in doing that,
both worth knowing before touching it again:

- **Normalisation is wholesale.** Turning it off also disables end-of-line handling, so a value
  arrives with whatever line endings the file holds — CRLF from ToDoList, which leaves a stray CR on
  each item (`"Alpha\r"`) and in comment text.
- **Folding it back afterwards is wrong**, which is how the first attempt at this got it. By then a CR
  that arrived as `&#xD;` can't be told from a literal one, and the spec exempts the reference from
  end-of-line handling precisely because it means a carriage return. This server's own writer emits
  `&#xD;` for a CR in an attribute, so folding would rewrite a scalar custom value or a `METADATA`
  blob containing CRLF — and the next unrelated save would commit it.

So nothing loaded is rewritten. The two places that split a value into items drop the carriage return
there (`SplitItems`, `DecodeListData`), which is right anyway since a CR beside the separator belongs
to the line break rather than to the item, and `ReadComments` tidies line endings for its caller.
ToDoList's own separator is a bare LF — `const TCHAR NEWLINE = '\n'` at the top of
`TDCCustomAttribData.cpp` — so writing LF matches the app's convention; the CRLF in its files comes
from its serialiser, not from the value.


**A date field needs `TDCCAF_SHOWTIMEOFDAY` (0x20) in `FEATURES` or the time is dropped.** The first
run appeared to lose the time off every date, which looked like an encoder bug. It wasn't: the
definitions in the harness are hand-authored and had `FEATURES="1"`, so ToDoList treated the fields
as date-only — it displayed them without a time and normalised the stored value on edit. With the
flag set, `46357.604167` both survives the round trip and renders as `01/12/2026 14:30`. If you add
a date field to the harness, set `FEATURES` to 33.

**A time period written as `90.000000 m` is a display artefact, not a storage form.** ToDoList
9.1.999.1 rewrote our `90.000000:I` that way, with an empty `VALUEDISPLAY`, which looked like the
separator might be wrong. The source says otherwise, and the empty display is the proof:

- `TDCCADATA::Set(const TDCTIMEPERIOD&)` is `"%lf:%lc"`, and `TDCCustomAttribData.cpp` is
  byte-identical between 9.1 and 9.2 — so `:I` isn't version-dependent.
- `TDCCADATA::IsTimePeriod()` takes the unit from the **last character**, and `IsValidUnits` is a
  case-sensitive switch over `'I','H','D','K','W','M','Y'`. `90.000000:I` passes it; `90.000000 m`
  does not.
- `TDCCUSTOMATTRIBUTEDEFINITION::FormatTimePeriod` asserts and returns an empty string for a value
  that isn't a valid period — exactly what that field's `VALUEDISPLAY` showed.

So 9.1 wrote a value its own formatter rejects. Worth knowing because such values exist in the wild:
this server reads a custom value as an opaque string, so one round-trips untouched, and a natural
value written over it comes out in the valid form.

## Re-running it

Needed when ToDoList changes its format — the cheap signal for that is `TDL_FILEFORMAT_CURRENT` in
`Core/ToDoList/TaskFile.h` moving off 12.

1. Build the harness below against `TodoListMcp.Core` and run it with the sample tasklist as the
   source and a scratch path as the target. It hand-authors a definition per data type (defining
   custom fields is the app's job, not this server's) and then writes the **values** through the real
   encoders.
2. Open the result in ToDoList, **edit something and save** — it won't write the file otherwise, and
   an unsaved file proves nothing. Setting a value through the app's own editor is better still,
   because then the app authored it.
3. For the auto lists, **type a value into the Auto single field** before saving. The app only folds
   values into `LISTDATA` on a UI edit, and the tab separator is what the auto-list fixture exists to
   capture. What you type doesn't matter — the tests assert the declared half and the one value the
   harness wrote (`typed-by-server`), not the collected values, so the asset stays reproducible.
3. Compare. `VALUEDISPLAY` is ToDoList's own rendering of what it read, so it shows whether a value
   was understood, and an empty one on a non-string field means it wasn't.

```csharp
using System.Text;
using TodoListMcp.Core;
using TodoListMcp.Core.Model;

var source = args[0];
var target = args[1];

var xml = File.ReadAllText(source, Encoding.Unicode).TrimStart('﻿');

// Defining custom fields is the ToDoList app's job, not this server's, so the definitions are
// hand-authored here. Only the VALUES below go through the code under test.
// FEATURES: 1 = TDCCAF_SORT, +32 = TDCCAF_SHOWTIMEOFDAY (needed on dates), +64 = TDCCAF_FILTER.
var defs = string.Concat(
    Def("SDATE", "Smoke date", 1, 33),
    Def("SZONED", "Smoke zoned date", 1, 33),
    Def("SEFF", "Smoke effort", 7, 1),
    Def("SEFFD", "Smoke effort days", 7, 1),
    Def("SEFFH", "Smoke effort hours", 7, 1),
    Def("SBOOL", "Smoke bool", 4, 1),
    Def("SINT", "Smoke integer", 2, 1),
    Def("SDBL", "Smoke decimal", 3, 1),
    Def("SFRAC", "Smoke fraction", 8, 1),
    Def("STEXT", "Smoke text", 0, 1),
    Def("SSTAGE", "Smoke stage", 512, 65, "Alpha\nBeta"),
    Def("STAGS", "Smoke tags", 1024, 65, "red\ngreen\nblue"),
    // Auto lists, for the tab half of LISTDATA. Give these task values the lists have never seen
    // (below) so the app has something to collect into them.
    Def("AFREE", "Auto single", 256, 65, "one\ntwo"),
    Def("ALOOSE", "Auto multi", 768, 65, "red\ngreen"));

var openTagEnd = xml.IndexOf('>', xml.IndexOf("<TODOLIST", StringComparison.Ordinal)) + 1;
File.WriteAllText(target, xml[..openTagEnd] + defs + xml[openTagEnd..], new UnicodeEncoding(false, true));

var doc = TodoListDocument.Load(target);
doc.UpdateTask(1, new UpdateTaskRequest
{
    CustomFields = new[]
    {
        new CustomFieldSet { Id = "SDATE", Value = "2026-12-01T14:30" },
        new CustomFieldSet { Id = "SZONED", Value = "2026-12-01T14:30:00Z" },
        new CustomFieldSet { Id = "SEFF", Value = "90 mins" },
        new CustomFieldSet { Id = "SEFFD", Value = "2.5 days" },
        new CustomFieldSet { Id = "SEFFH", Value = "3h" },
        new CustomFieldSet { Id = "SBOOL", Value = "true" },
        new CustomFieldSet { Id = "SINT", Value = "007" },
        new CustomFieldSet { Id = "SDBL", Value = "3.5" },
        new CustomFieldSet { Id = "SFRAC", Value = "3/4" },
        new CustomFieldSet { Id = "STEXT", Value = "plain text" },
        new CustomFieldSet { Id = "SSTAGE", Value = "alpha" },
        new CustomFieldSet { Id = "STAGS", Value = "RED\nBlue\nred" },
        // "typed-by-server" is asserted by CustomFieldAutoListTests, so keep it verbatim.
        new CustomFieldSet { Id = "AFREE", Value = "typed-by-server" },
        new CustomFieldSet { Id = "ALOOSE", Value = "blue\nyellow" },
    },
});
doc.Save();

foreach (var f in doc.GetTask(1)!.CustomFields)
    Console.WriteLine($"{f.Id,-8} {f.Value.Replace("\n", "\\n")}");

static string Def(string id, string label, int type, int features, string? listData = null) =>
    $"<CUSTOMATTRIBDEF ID=\"{id}\" LABEL=\"{label}\" COLTITLE=\"{label}\" TYPE=\"{type}\" "
    + $"ENABLED=\"1\" FEATURES=\"{features}\""
    + (listData is null ? "" : $" LISTDATA=\"{listData.Replace("\n", "&#10;")}\"")
    + "/>";
```

The `TYPE` codes are the data type in the low byte and the list type in the high byte: date 1,
integer 2, double 3, bool 4, icon 5, fileLink 6, timePeriod 7, fraction 8, calculation 9; fixed list
`0x0200`, fixed multi-select `0x0400`, auto list `0x0100`. So 517 is a fixed icon list and 1024 a
fixed multi-select of strings.
