using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using TodoListMcp.Core.Model;

namespace TodoListMcp.Core;

/// <summary>
/// Reads and writes AbstractSpoon ToDoList (.tdl) files with format fidelity.
///
/// Key format facts honoured here:
///  - Files are UTF-16 (LE, with BOM) and declare encoding="utf-16".
///  - Dates are OLE-automation serials (days since 1899-12-30) → DateTime.FromOADate / ToOADate.
///  - PRIORITY is a 0–10 scale; -2 means "no priority".
///  - Notes live in a &lt;COMMENTS&gt; child element (COMMENTSTYPE="PLAIN_TEXT"), not an attribute.
///  - Assignees (&lt;PERSON&gt;), categories (&lt;CATEGORY&gt;) and file links (&lt;FILEREFPATH&gt;) are
///    multi-value child elements. ToDoList writes them as repeated child elements even for a single
///    value, so writes always emit elements to match its on-disk format; the single-value attribute
///    form (e.g. ALLOCATEDTO="x") is only a legacy form still accepted on read.
///  - A task is "done" when it has a DONEDATE.
///
/// Mutations operate directly on the loaded XML tree so that attributes and elements this
/// class does not understand are preserved across a load/save round-trip.
/// </summary>
public sealed class TodoListDocument
{
    private readonly XDocument _doc;
    private readonly XElement _root;
    private readonly IClock _clock;

    /// <summary>Path the document was loaded from, if any.</summary>
    public string? FilePath { get; private set; }

    /// <summary>Value written to LASTMODBY on mutated tasks.</summary>
    public string ModifiedBy { get; set; } = "TodoListMcp";

    /// <summary>
    /// True once a mutation has actually changed the document since it was loaded. Callers use
    /// this to skip rewriting the file when an operation was a no-op (e.g. deleting a missing ID).
    /// </summary>
    public bool IsDirty { get; private set; }

    private TodoListDocument(XDocument doc, IClock clock, string? path)
    {
        _doc = doc;
        _root = doc.Root ?? throw new InvalidTdlException("The file contains no root element.");
        if (_root.Name.LocalName != "TODOLIST")
            throw new InvalidTdlException($"Unexpected root element <{_root.Name.LocalName}>; expected <TODOLIST>.");
        _clock = clock;
        FilePath = path;
        // Normalise the declaration so a save always advertises utf-16.
        _doc.Declaration = new XDeclaration("1.0", "utf-16", null);
    }

    // ---- Loading / saving --------------------------------------------------

    /// <summary>Loads a .tdl file from disk (encoding auto-detected from the BOM).</summary>
    public static TodoListDocument Load(string path, IClock? clock = null)
    {
        XDocument doc;
        try
        {
            using var reader = WithoutAttributeNormalisation(new XmlTextReader(path));
            doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            FoldAttributeLineEndings(doc);
        }
        catch (XmlException ex)
        {
            throw new InvalidTdlException($"'{path}' is not valid XML: {ex.Message}", ex);
        }
        return new TodoListDocument(doc, clock ?? SystemClock.Instance, path);
    }

    /// <summary>Parses a .tdl document from an in-memory string (used by tests).</summary>
    public static TodoListDocument Parse(string xml, IClock? clock = null)
    {
        XDocument doc;
        try
        {
            using var reader = WithoutAttributeNormalisation(new XmlTextReader(new StringReader(xml)));
            doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            FoldAttributeLineEndings(doc);
        }
        catch (XmlException ex)
        {
            throw new InvalidTdlException($"Document is not valid XML: {ex.Message}", ex);
        }
        return new TodoListDocument(doc, clock ?? SystemClock.Instance, null);
    }

    /// <summary>
    /// Turns off XML attribute-value normalisation, which both load paths need. ToDoList writes a
    /// multi-select value and a list's LISTDATA as a literal newline inside the attribute, and writes
    /// no character references at all; a normalising parser is obliged to replace that newline with a
    /// space, which silently runs the items together before any of this code sees them. A tab matters
    /// for the same reason — LISTDATA separates a list's declared items from its auto-collected ones
    /// with one. CRLF still folds to LF, which is the separator the splitting code expects.
    ///
    /// DTD processing is prohibited and the resolver dropped to keep the defaults
    /// <see cref="XDocument.Load(Stream)"/> applied before.
    /// </summary>
    private static XmlTextReader WithoutAttributeNormalisation(XmlTextReader reader)
    {
        reader.Normalization = false;
        reader.DtdProcessing = DtdProcessing.Prohibit;
        reader.XmlResolver = null;
        return reader;
    }

    /// <summary>
    /// Folds CRLF and a lone CR to LF in attribute values, which is what a normalising parser would
    /// have done. Turning normalisation off is wholesale — it stops a newline inside an attribute
    /// becoming a space, which is the point, but it also switches off end-of-line folding, leaving a
    /// stray CR on every item of a multi-value attribute ToDoList wrote with CRLF.
    ///
    /// Character data is deliberately left exactly as loaded, which is also a small gain in fidelity
    /// over the normalising reader this replaced. A CR there may be one the app meant to store — an
    /// opaque CUSTOMCOMMENTS payload is bytes, not text — and a CR written as <c>&amp;#xD;</c> is
    /// exempt from end-of-line handling altogether, so neither can be folded without risking a
    /// rewrite that an unrelated save would then commit. Readers that want tidy line endings do it at
    /// the point of use: see <see cref="ReadComments"/>.
    /// </summary>
    private static void FoldAttributeLineEndings(XDocument doc)
    {
        foreach (var a in doc.Descendants().Attributes())
        {
            if (!a.Value.Contains('\r')) continue;
            a.Value = a.Value.Replace("\r\n", "\n").Replace('\r', '\n');
        }
    }

    /// <summary>Saves back to <see cref="FilePath"/> atomically (temp file + replace).</summary>
    public void Save()
    {
        if (FilePath is null)
            throw new InvalidOperationException("This document was not loaded from a file; use SaveAs.");
        SaveAs(FilePath);
    }

    /// <summary>Saves to the given path atomically, preserving UTF-16 encoding and BOM.</summary>
    public void SaveAs(string path)
    {
        var tmp = path + ".tmp";
        WriteToFile(tmp);
        if (File.Exists(path))
            File.Replace(tmp, path, null);
        else
            File.Move(tmp, path);
        FilePath = path;
    }

    private void WriteToFile(string path)
    {
        var settings = new XmlWriterSettings
        {
            // UTF-16 little-endian, with BOM — matches what ToDoList writes.
            Encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            Indent = false,
            OmitXmlDeclaration = false,
        };
        using var stream = File.Create(path);
        using var writer = XmlWriter.Create(stream, settings);
        _doc.Save(writer);
    }

    /// <summary>Serialises to an XML string (UTF-16 declaration); used by tests and diagnostics.</summary>
    public string ToXmlString()
    {
        var sb = new StringBuilder();
        var settings = new XmlWriterSettings { Indent = false, OmitXmlDeclaration = false };
        using (var writer = XmlWriter.Create(sb, settings))
            _doc.Save(writer);
        return sb.ToString();
    }

    // ---- Reading -----------------------------------------------------------

    public string? ProjectName => (string?)_root.Attribute("PROJECTNAME");

    public int? NextUniqueId => (int?)_root.Attribute("NEXTUNIQUEID");

    /// <summary>
    /// The custom-field definitions declared on this list (the &lt;CUSTOMATTRIBDEF&gt; elements) — the
    /// available custom fields, their types and, for list fields, their values. Empty when the list
    /// defines none. Read-only: this server edits task values, not the definitions themselves.
    /// </summary>
    public IReadOnlyList<CustomAttributeDefinition> GetCustomAttributeDefinitions() =>
        CustomAttributeFormat.ReadDefinitions(_root);

    /// <summary>All top-level tasks with their full subtree.</summary>
    public IReadOnlyList<TodoTask> GetTasks()
    {
        var taskIds = AllTaskIds();
        var defs = CustomAttributeFormat.DefinitionMap(_root);
        return _root.Elements("TASK").Select(e => Project(e, taskIds, defs)).ToList();
    }

    /// <summary>A single task (with its subtree), or null if not found.</summary>
    public TodoTask? GetTask(int id)
    {
        var e = FindTaskElement(id);
        return e is null ? null : Project(e);
    }

    /// <summary>
    /// The task's display path — the backslash-joined titles of its ancestors with a trailing
    /// backslash, matching the Path column ToDoList snapshots into its time log. Empty for a
    /// top-level task; null when the task is not found.
    /// </summary>
    public string? GetTaskPath(int id)
    {
        var e = FindTaskElement(id);
        if (e is null) return null;
        var titles = new List<string>();
        for (var p = e.Parent; p is not null && p.Name.LocalName == "TASK"; p = p.Parent)
            titles.Add((string?)p.Attribute("TITLE") ?? "");
        if (titles.Count == 0) return "";
        titles.Reverse();
        return string.Join("\\", titles) + "\\";
    }

    /// <summary>Flat list of tasks matching every supplied criterion.</summary>
    public IReadOnlyList<TodoTask> Search(TaskQuery query)
    {
        // A custom-field value only means something paired with a field ID; reject the lone value
        // rather than silently ignoring it and returning an unfiltered result.
        if (!string.IsNullOrWhiteSpace(query.CustomFieldValue) && string.IsNullOrWhiteSpace(query.CustomFieldId))
            throw new ArgumentException(
                "customFieldValue requires customFieldId.", nameof(query));

        var results = new List<TodoTask>();
        var taskIds = AllTaskIds();
        var defs = CustomAttributeFormat.DefinitionMap(_root);
        foreach (var e in _root.Descendants("TASK"))
        {
            var t = Project(e, taskIds, defs, includeSubtasks: false);
            if (Matches(t, query))
                results.Add(t);
        }
        return results;
    }

    private static bool Matches(TodoTask t, TaskQuery q)
    {
        if (!string.IsNullOrWhiteSpace(q.Text))
        {
            var needle = q.Text.Trim();
            var inTitle = t.Title.Contains(needle, StringComparison.OrdinalIgnoreCase);
            var inComments = t.Comments?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false;
            if (!inTitle && !inComments) return false;
        }
        if (!string.IsNullOrWhiteSpace(q.Category) &&
            !t.Categories.Any(c => c.Equals(q.Category.Trim(), StringComparison.OrdinalIgnoreCase)))
            return false;
        if (!string.IsNullOrWhiteSpace(q.Person) &&
            !t.AllocatedTo.Any(p => p.Equals(q.Person.Trim(), StringComparison.OrdinalIgnoreCase)))
            return false;
        if (q.Completed is bool done && t.IsDone != done) return false;
        if (q.Flagged is bool flagged && t.IsFlagged != flagged) return false;
        if (q.MinPriority is int min && (t.Priority ?? -1) < min) return false;
        if (q.MinRisk is int minRisk && (t.Risk ?? -1) < minRisk) return false;
        if (!string.IsNullOrWhiteSpace(q.Status) &&
            !string.Equals(t.Status, q.Status.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(q.ExternalId) &&
            !string.Equals(t.ExternalId, q.ExternalId.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(q.Version) &&
            !string.Equals(t.Version, q.Version.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(q.AllocatedBy) &&
            !string.Equals(t.AllocatedBy, q.AllocatedBy.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;

        var estHours = InHours(t.TimeEstimate, t.TimeEstimateUnit);
        if (q.MinEstimateHours is double minE && (estHours is null || estHours < minE)) return false;
        if (q.MaxEstimateHours is double maxE && (estHours is null || estHours > maxE)) return false;

        var spentHours = InHours(t.TimeSpent, t.TimeSpentUnit);
        if (q.MinSpentHours is double minS && (spentHours is null || spentHours < minS)) return false;
        if (q.MaxSpentHours is double maxS && (spentHours is null || spentHours > maxS)) return false;

        if (!string.IsNullOrWhiteSpace(q.CustomFieldId))
        {
            var field = t.CustomFields.FirstOrDefault(
                c => c.Id.Equals(q.CustomFieldId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (field is null) return false;
            if (!string.IsNullOrWhiteSpace(q.CustomFieldValue) && !CustomFieldValueMatches(field, q.CustomFieldValue.Trim()))
                return false;
        }
        return true;
    }

    /// <summary>
    /// True when a task's custom-field value matches the search term: any item equals it
    /// (case-insensitive) — covering multi-select fields — or the raw value contains it as a substring.
    /// </summary>
    private static bool CustomFieldValueMatches(CustomFieldValue field, string needle) =>
        field.Values.Any(v => v.Equals(needle, StringComparison.OrdinalIgnoreCase))
        || field.Value.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private TodoTask Project(XElement e, bool includeSubtasks = true) =>
        Project(e, AllTaskIds(), CustomAttributeFormat.DefinitionMap(_root), includeSubtasks);

    private TodoTask Project(
        XElement e, HashSet<int> taskIds,
        IReadOnlyDictionary<string, CustomAttributeDefinition> defs, bool includeSubtasks = true) => new()
    {
        Id = (int?)e.Attribute("ID") ?? 0,
        Title = (string?)e.Attribute("TITLE") ?? "",
        ExternalId = TrimToNull((string?)e.Attribute("EXTERNALID")),
        Comments = ReadComments(e),
        CommentsSource = ReadCommentsSource(e),
        CommentsFormat = ReadCommentsFormat(e),
        Priority = ReadScale(e, "PRIORITY"),
        Risk = ReadScale(e, "RISK"),
        Status = TrimToNull((string?)e.Attribute("STATUS")),
        Version = TrimToNull((string?)e.Attribute("VERSION")),
        IsFlagged = (string?)e.Attribute("FLAG") == "1",
        IsLocked = IsTaskLocked(e),
        PercentDone = (int?)e.Attribute("PERCENTDONE") ?? 0,
        TimeEstimate = ReadTime(e, "TIMEESTIMATE"),
        TimeEstimateUnit = ReadTime(e, "TIMEESTIMATE") is null
            ? null : TimeUnits.ToWord(ReadTimeUnit(e, "TIMEESTUNITS")),
        TimeSpent = ReadTime(e, "TIMESPENT"),
        TimeSpentUnit = ReadTime(e, "TIMESPENT") is null
            ? null : TimeUnits.ToWord(ReadTimeUnit(e, "TIMESPENTUNITS")),
        IsDone = e.Attribute("DONEDATE") is { } d && !string.IsNullOrWhiteSpace(d.Value),
        IsGoodAsDone = (string?)e.Attribute("GOODASDONE") == "1",
        DueDate = ReadOaDate(e, "DUEDATE"),
        StartDate = ReadOaDate(e, "STARTDATE"),
        DoneDate = ReadOaDate(e, "DONEDATE"),
        CreationDate = ReadOaDate(e, "CREATIONDATE"),
        LastModified = ReadOaDate(e, "LASTMOD"),
        Categories = ReadMulti(e, "CATEGORY", "CATEGORY"),
        AllocatedTo = ReadMulti(e, "ALLOCATEDTO", "PERSON"),
        AllocatedBy = TrimToNull((string?)e.Attribute("ALLOCATEDBY")),
        FileLinks = ReadMulti(e, "FILEREFPATH", "FILEREFPATH", trim: false),
        Dependencies = ReadDepends(e, taskIds),
        Recurrence = RecurrenceFormat.Read(e),
        CustomFields = CustomAttributeFormat.ReadValues(e, defs),
        Position = (string?)e.Attribute("POSSTRING") ?? "",
        Subtasks = includeSubtasks
            ? e.Elements("TASK").Select(child => Project(child, taskIds, defs)).ToList()
            : Array.Empty<TodoTask>(),
    };

    private static string? ReadComments(XElement e)
    {
        var child = e.Element("COMMENTS");
        var text = child is not null ? child.Value : (string?)e.Attribute("COMMENTS");

        // ToDoList writes CRLF here, and the reader no longer folds line endings in character data
        // (see FoldAttributeLineEndings for why), so tidy them for the caller instead. Only this
        // projection changes — the element keeps what the app wrote, so a save stays faithful and the
        // rich CUSTOMCOMMENTS payload beside it is never touched.
        if (text is null || !text.Contains('\r')) return text;
        return text.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    /// <summary>
    /// Reads the comment format (COMMENTSTYPE) as a friendly name; "plain" when comments exist
    /// without an explicit type, and null when the task has no comments at all.
    /// </summary>
    private static string? ReadCommentsFormat(XElement e)
    {
        var type = (string?)e.Attribute("COMMENTSTYPE");
        if (!string.IsNullOrWhiteSpace(type)) return CommentFormat.ToFriendly(type);
        // No explicit type: a rich <CUSTOMCOMMENTS> payload means formatted-but-unknown, not plain
        // (and HasFormattedComments agrees, so the guard and the reported format stay consistent).
        if (e.Element("CUSTOMCOMMENTS") is not null) return CommentFormat.Unknown;
        var hasComments = e.Element("COMMENTS") is not null || e.Attribute("COMMENTS") is not null;
        return hasComments ? CommentFormat.PlainText : null;
    }

    /// <summary>
    /// Decodes the editable comment source from &lt;CUSTOMCOMMENTS&gt;, but only for the formats this
    /// server can re-author (markdown/html) — making a read → edit → write round-trip lossless. Null
    /// for plain (use the &lt;COMMENTS&gt; mirror) and for rich/spreadsheet/unknown formats, whose
    /// payloads are opaque and can't be written back, so the mirror stays their only surfaced text.
    /// </summary>
    private static string? ReadCommentsSource(XElement e)
    {
        var format = ReadCommentsFormat(e);
        if (format is not (CommentFormat.Markdown or CommentFormat.Html)) return null;
        return CommentFormat.DecodeCustomComments(e.Element("CUSTOMCOMMENTS")?.Value);
    }

    /// <summary>
    /// True when a task carries formatted (non-plain-text) comments — a content-control type other
    /// than PLAIN_TEXT, or a &lt;CUSTOMCOMMENTS&gt; rich payload. Overwriting these via
    /// <see cref="SetComments"/> would discard the formatting, so <see cref="UpdateTask"/> refuses
    /// unless the caller opts in.
    /// </summary>
    private static bool HasFormattedComments(XElement e)
    {
        if (e.Element("CUSTOMCOMMENTS") is not null) return true;
        var type = (string?)e.Attribute("COMMENTSTYPE");
        return !string.IsNullOrWhiteSpace(type)
            && !string.Equals(type.Trim(), "PLAIN_TEXT", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads a 0–10 scale attribute (PRIORITY/RISK); ToDoList's -2 "unset" maps to null.</summary>
    private static int? ReadScale(XElement e, string name)
    {
        var p = (int?)e.Attribute(name);
        return p is null or < 0 ? null : p;
    }

    /// <summary>Trims and collapses empty/whitespace to null, so read and write agree on "unset".</summary>
    private static string? TrimToNull(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Reads a time amount (a plain decimal in its unit); ToDoList's 0 "no time" maps to null.</summary>
    private static double? ReadTime(XElement e, string name)
    {
        var s = (string?)e.Attribute(name);
        if (string.IsNullOrWhiteSpace(s)) return null;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
    }

    /// <summary>Reads a *UNITS attribute; ToDoList defaults to hours when it's missing or unrecognised.</summary>
    private static TimeUnit ReadTimeUnit(XElement e, string name)
    {
        var s = (string?)e.Attribute(name);
        if (!string.IsNullOrWhiteSpace(s) && TimeUnits.FromFileCode(s.Trim()[0]) is TimeUnit u)
            return u;
        return TimeUnit.Hours;
    }

    /// <summary>Normalises a projected value + unit-word to hours for comparison; null when no value.</summary>
    private static double? InHours(double? value, string? unitWord)
    {
        if (value is not double v) return null;
        return TimeUnits.TryParse(unitWord, out var u) ? TimeUnits.ToHours(v, u) : v;
    }

    /// <summary>
    /// Reads a multi-value field from its attribute (legacy single-value form) and repeated child
    /// elements, de-duplicating case-insensitively to match ToDoList (its <c>AddTaskArrayItem</c>
    /// skips a value already present case-insensitively). When <paramref name="trim"/> is false the
    /// kept values are surfaced verbatim — used for file links, which must not be normalised.
    /// </summary>
    private static IReadOnlyList<string> ReadMulti(XElement e, string attrName, string childName, bool trim = true)
    {
        var values = new List<string>();
        var attr = (string?)e.Attribute(attrName);
        if (!string.IsNullOrWhiteSpace(attr)) values.Add(trim ? attr.Trim() : attr);
        foreach (var c in e.Elements(childName))
            if (!string.IsNullOrWhiteSpace(c.Value)) values.Add(trim ? c.Value.Trim() : c.Value);
        return values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Reads the task-ordering dependencies (&lt;DEPENDS&gt; child elements). The element body is the
    /// local dependee task ID and the optional DEPENDSLEADIN attribute is a lead/lag in days. Only
    /// local (integer-bodied) references are surfaced; cross-tasklist <c>tasklist?id</c> bodies are
    /// left on the element and round-tripped, but not reported. Duplicate dependees collapse to the
    /// first, matching how ToDoList keys a dependency by its task. Dependencies on a task no longer
    /// in the list (<paramref name="taskIds"/>) are weeded out, mirroring ToDoList's read filter
    /// (<c>GetTaskLocalDependencies</c>); the stale element stays on disk until a delete prunes it.
    /// </summary>
    private static IReadOnlyList<TaskDependency> ReadDepends(XElement e, HashSet<int> taskIds)
    {
        var deps = new List<TaskDependency>();
        foreach (var c in e.Elements("DEPENDS"))
        {
            var body = c.Value?.Trim();
            if (string.IsNullOrEmpty(body)) continue;
            if (!int.TryParse(body, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) continue;
            if (!taskIds.Contains(id)) continue;
            int? leadIn = null;
            var lead = (string?)c.Attribute("DEPENDSLEADIN");
            // ToDoList conflates a zero lead-in with no lead-in (GetItemValueI returns 0 either way,
            // and it omits the attribute on write), so surface an explicit "0" as null too.
            if (!string.IsNullOrWhiteSpace(lead)
                && int.TryParse(lead.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var li)
                && li != 0)
                leadIn = li;
            deps.Add(new TaskDependency { DependsOnId = id, LeadInDays = leadIn });
        }
        return deps.GroupBy(d => d.DependsOnId).Select(g => g.First()).ToList();
    }

    private static DateTime? ReadOaDate(XElement e, string name)
    {
        var s = (string?)e.Attribute(name);
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var oa) && oa > 0)
        {
            try { return DateTime.FromOADate(oa); }
            catch (ArgumentException) { return null; }
        }
        return null;
    }

    // ---- Mutations ---------------------------------------------------------

    public TodoTask AddTask(AddTaskRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Title))
            throw new ArgumentException("Title must not be empty.", nameof(req));

        var parent = req.ParentId is int pid
            ? FindTaskElement(pid) ?? throw new TaskNotFoundException(pid)
            : _root;

        // Check and encode custom-field assignments before allocating an ID or building anything, so a
        // rejected field makes the whole add a no-op (no burned ID, document untouched). Empty values
        // go through the same check rather than being filtered out first: they have nothing to clear
        // on a new task, but an unknown or calculation field ID has to be refused here exactly as it
        // would be on an update.
        var customToSet = PrepareCustomFields(req.CustomFields);

        var now = _clock.Now;
        var e = new XElement("TASK",
            new XAttribute("ID", AllocateId()),
            new XAttribute("TITLE", req.Title));
        e.SetAttributeValue("PERCENTDONE", 0);
        SetOaDate(e, "CREATIONDATE", now);
        e.SetAttributeValue("CREATIONDATESTRING", FormatStamp(now));

        if (req.Priority is int pr) e.SetAttributeValue("PRIORITY", ClampScale(pr));
        if (req.Risk is int rk) e.SetAttributeValue("RISK", ClampScale(rk));
        if (req.PercentDone is int pd) e.SetAttributeValue("PERCENTDONE", Math.Clamp(pd, 0, 100));
        if (req.TimeEstimate is double te)
            SetTime(e, "TIMEESTIMATE", "TIMEESTUNITS", te, req.TimeEstimateUnit ?? TimeUnit.Hours);
        if (req.TimeSpent is double ts)
            SetTime(e, "TIMESPENT", "TIMESPENTUNITS", ts, req.TimeSpentUnit ?? TimeUnit.Hours);
        if (req.Comments is not null) SetComments(e, req.Comments, req.CommentsFormat);
        if (req.DueDate is DateTime due) SetDueDate(e, due);
        if (req.StartDate is DateTime start) SetStartDate(e, start);
        if (req.Status is not null) SetStatus(e, req.Status);
        if (req.Version is not null) SetVersion(e, req.Version);
        if (req.Flag) SetFlag(e, true);
        if (req.ExternalId is not null) SetExternalId(e, req.ExternalId);
        SetMulti(e, "CATEGORY", "CATEGORY", req.Categories);
        SetMulti(e, "ALLOCATEDTO", "PERSON", req.AllocatedTo);
        SetMulti(e, "FILEREFPATH", "FILEREFPATH", req.FileLinks, trim: false);
        if (req.AllocatedBy is not null) SetAllocatedBy(e, req.AllocatedBy);
        foreach (var f in customToSet) CustomAttributeFormat.Apply(e, f);
        Touch(e, now);

        var siblings = parent.Elements("TASK").ToList();
        if (req.Index is int idx && idx >= 0 && idx < siblings.Count)
            siblings[idx].AddBeforeSelf(e);
        else
            parent.Add(e);

        Renumber();
        TouchRoot(now);
        return Project(e);
    }

    public TodoTask UpdateTask(int id, UpdateTaskRequest req)
    {
        var e = FindTaskElement(id) ?? throw new TaskNotFoundException(id);
        EnsureNotLocked(e);
        // Validate the formatted-comments guard up front, before any mutation, so a refused
        // update never leaves the document partially changed (mirrors EnsureNotLocked).
        if (req.Comments is not null && !req.ReplaceFormattedComments && HasFormattedComments(e))
        {
            var fmt = ReadCommentsFormat(e);
            throw new FormattedCommentsException(
                id, string.IsNullOrEmpty(fmt) || fmt == CommentFormat.PlainText ? "formatted" : fmt);
        }
        // Check custom-field assignments up front too, so a rejected field (unknown, a calculation, or
        // a value that doesn't fit its type) leaves the document untouched rather than half-applied.
        var customToSet = PrepareCustomFields(req.CustomFields);
        var now = _clock.Now;

        if (req.Title is not null) e.SetAttributeValue("TITLE", req.Title);
        if (req.Comments is not null) SetComments(e, req.Comments, req.CommentsFormat);
        if (req.ExternalId is not null) SetExternalId(e, req.ExternalId);
        if (req.Status is not null) SetStatus(e, req.Status);
        if (req.Version is not null) SetVersion(e, req.Version);
        if (req.AllocatedBy is not null) SetAllocatedBy(e, req.AllocatedBy);
        if (req.Flag is bool flag) SetFlag(e, flag);

        if (req.ClearPriority) e.SetAttributeValue("PRIORITY", null);
        else if (req.Priority is int p) e.SetAttributeValue("PRIORITY", ClampScale(p));

        if (req.ClearRisk) e.SetAttributeValue("RISK", null);
        else if (req.Risk is int r) e.SetAttributeValue("RISK", ClampScale(r));

        if (req.PercentDone is int pd) e.SetAttributeValue("PERCENTDONE", Math.Clamp(pd, 0, 100));

        UpdateTime(e, "TIMEESTIMATE", "TIMEESTUNITS", req.ClearTimeEstimate, req.TimeEstimate, req.TimeEstimateUnit);
        UpdateTime(e, "TIMESPENT", "TIMESPENTUNITS", req.ClearTimeSpent, req.TimeSpent, req.TimeSpentUnit);

        if (req.ClearDueDate)
        {
            e.SetAttributeValue("DUEDATE", null);
            e.SetAttributeValue("DUEDATESTRING", null);
        }
        else if (req.DueDate is DateTime due)
        {
            SetDueDate(e, due);
        }

        if (req.ClearStartDate)
        {
            e.SetAttributeValue("STARTDATE", null);
            e.SetAttributeValue("STARTDATESTRING", null);
        }
        else if (req.StartDate is DateTime start)
        {
            SetStartDate(e, start);
        }

        if (req.Categories is not null) SetMulti(e, "CATEGORY", "CATEGORY", req.Categories);
        if (req.AllocatedTo is not null) SetMulti(e, "ALLOCATEDTO", "PERSON", req.AllocatedTo);
        if (req.FileLinks is not null) SetMulti(e, "FILEREFPATH", "FILEREFPATH", req.FileLinks, trim: false);
        foreach (var f in customToSet) CustomAttributeFormat.Apply(e, f);

        Touch(e, now);
        TouchRoot(now);
        return Project(e);
    }

    /// <summary>
    /// Adds <paramref name="deltaHours"/> to a task's TIMESPENT, keeping the task's existing unit
    /// (defaulting to hours when none is set), clamped at ≥ 0. Mirrors ToDoList's delta add
    /// (<c>TDCTIMEPERIOD::AddTime</c>) used by the logged-time "Add to time spent" option. A zero
    /// delta is a no-op. The amount is converted into the task's unit via the fixed working-week
    /// convention, so adding hours to a task measured in days reconciles consistently.
    /// </summary>
    public TodoTask IncrementTimeSpent(int id, double deltaHours)
    {
        var e = FindTaskElement(id) ?? throw new TaskNotFoundException(id);
        EnsureNotLocked(e);
        if (deltaHours == 0) return Project(e);

        var unit = ReadTimeUnit(e, "TIMESPENTUNITS");
        var currentHours = TimeUnits.ToHours(ReadTime(e, "TIMESPENT") ?? 0, unit);
        var newValue = TimeUnits.FromHours(Math.Max(0, currentHours + deltaHours), unit);

        var now = _clock.Now;
        SetTime(e, "TIMESPENT", "TIMESPENTUNITS", newValue, unit);
        Touch(e, now);
        TouchRoot(now);
        return Project(e);
    }

    public TodoTask CompleteTask(int id)
    {
        var e = FindTaskElement(id) ?? throw new TaskNotFoundException(id);
        EnsureNotLocked(e);
        // A recurring task can't be faithfully completed by stamping a done date: ToDoList advances the
        // series on completion (reopen or spawn the next), which this server deliberately doesn't do.
        // Refuse with guidance rather than silently ending the series. A "once" rule reads as null here.
        if (RecurrenceFormat.Read(e) is not null)
            throw new RecurringTaskCompletionException(id);
        var now = _clock.Now;
        SetOaDate(e, "DONEDATE", now);
        e.SetAttributeValue("DONEDATESTRING", FormatStamp(now));
        e.SetAttributeValue("PERCENTDONE", 100);
        // An explicitly-completed task is always "good as done"; keep ToDoList's cached flag in sync.
        e.SetAttributeValue("GOODASDONE", 1);
        Touch(e, now);
        TouchRoot(now);
        return Project(e);
    }

    public TodoTask ReopenTask(int id)
    {
        var e = FindTaskElement(id) ?? throw new TaskNotFoundException(id);
        EnsureNotLocked(e);
        var now = _clock.Now;
        e.SetAttributeValue("DONEDATE", null);
        e.SetAttributeValue("DONEDATESTRING", null);
        e.SetAttributeValue("PERCENTDONE", 0);
        // Clear the cached "done" flag; ToDoList recomputes any subtask-rollup on next load.
        e.SetAttributeValue("GOODASDONE", null);
        Touch(e, now);
        TouchRoot(now);
        return Project(e);
    }

    /// <summary>Removes a task and its subtree. Returns false if the ID was not found.</summary>
    public bool DeleteTask(int id)
    {
        var e = FindTaskElement(id);
        if (e is null) return false;
        // Mirror ToDoList: refuse to delete a locked task, or to delete a child out of a locked
        // parent. A locked descendant does not block deleting an ancestor (bCheckChildren=FALSE).
        EnsureNotLocked(e);
        EnsureParentNotLocked(e);

        // Collect every ID in the subtree about to go, so they can be pruned from the dependencies
        // of the tasks that remain — ToDoList does this on delete (RemoveOrphanTaskLocalDependencies).
        var removedIds = e.DescendantsAndSelf("TASK")
            .Select(t => (int?)t.Attribute("ID") ?? 0)
            .Where(x => x > 0)
            .ToHashSet();

        var now = _clock.Now;
        e.Remove();
        PruneLocalDependenciesOn(removedIds, now);
        Renumber();
        TouchRoot(now);
        return true;
    }

    /// <summary>
    /// Moves a task under a new parent (null = top level) at the given zero-based index
    /// (null = append). Throws if the move would create a cycle.
    /// </summary>
    public TodoTask MoveTask(int id, int? newParentId, int? index = null)
    {
        var e = FindTaskElement(id) ?? throw new TaskNotFoundException(id);
        // Mirror ToDoList: refuse to move a locked task, to move it out of a locked parent, or
        // into a locked destination parent. A locked descendant does not block the move.
        EnsureNotLocked(e);
        EnsureParentNotLocked(e);
        var parent = newParentId is int pid
            ? FindTaskElement(pid) ?? throw new TaskNotFoundException(pid)
            : _root;
        if (parent != _root)
            EnsureNotLocked(parent);

        if (parent != _root && (parent == e || e.Descendants("TASK").Any(d => d == parent)))
            throw new InvalidOperationException("Cannot move a task into itself or one of its descendants.");

        var now = _clock.Now;
        e.Remove();
        var siblings = parent.Elements("TASK").ToList();
        if (index is int idx && idx >= 0 && idx < siblings.Count)
            siblings[idx].AddBeforeSelf(e);
        else
            parent.Add(e);

        // The moved task's parent/position changed, so stamp it — mirroring AddTask. The
        // renumbered siblings only get derived POS/POSSTRING and are left unstamped, as in AddTask.
        Touch(e, now);
        Renumber();
        TouchRoot(now);
        return Project(e);
    }

    /// <summary>
    /// Adds (or updates) a dependency: makes task <paramref name="id"/> depend on
    /// <paramref name="dependsOnId"/>, with an optional lead/lag in days. Re-adding an existing
    /// dependee replaces its lead-in. The dependee must exist in this list and may not be the task
    /// itself. Cross-tasklist DEPENDS already on the task are left untouched.
    /// </summary>
    public TodoTask AddDependency(int id, int dependsOnId, int? leadIn = null)
    {
        var e = FindTaskElement(id) ?? throw new TaskNotFoundException(id);
        EnsureNotLocked(e);
        if (dependsOnId == id)
            throw new ArgumentException("A task cannot depend on itself.", nameof(dependsOnId));
        if (FindTaskElement(dependsOnId) is null)
            throw new TaskNotFoundException(dependsOnId);

        var now = _clock.Now;
        var existing = DependsElements(e, dependsOnId);
        // Keep (or create) one element and drop any duplicates, so the on-disk form matches
        // ToDoList's invariant that a dependee appears at most once.
        var dep = existing.FirstOrDefault();
        if (dep is null)
        {
            dep = new XElement("DEPENDS", dependsOnId.ToString(CultureInfo.InvariantCulture));
            e.Add(dep);
        }
        else
        {
            for (var i = 1; i < existing.Count; i++) existing[i].Remove();
        }
        // A zero (or unset) lead-in is ToDoList's default, written as the bare element with no
        // attribute; only a non-zero offset emits DEPENDSLEADIN.
        dep.SetAttributeValue("DEPENDSLEADIN",
            leadIn is int li && li != 0 ? li.ToString(CultureInfo.InvariantCulture) : null);
        Touch(e, now);
        TouchRoot(now);
        return Project(e);
    }

    /// <summary>
    /// Removes the dependency from task <paramref name="id"/> on <paramref name="dependsOnId"/>.
    /// A no-op (the task is returned unchanged, the document left clean) when no such dependency
    /// exists. Cross-tasklist DEPENDS are left untouched.
    /// </summary>
    public TodoTask RemoveDependency(int id, int dependsOnId)
    {
        var e = FindTaskElement(id) ?? throw new TaskNotFoundException(id);
        EnsureNotLocked(e);
        var matches = DependsElements(e, dependsOnId);
        if (matches.Count == 0) return Project(e);

        var now = _clock.Now;
        foreach (var m in matches) m.Remove();
        Touch(e, now);
        TouchRoot(now);
        return Project(e);
    }

    /// <summary>
    /// Sets (or replaces) a task's recurrence rule from <paramref name="req"/>. The rule is validated
    /// (mirroring ToDoList's own checks) before any change, so an invalid request throws and leaves the
    /// document untouched. Any existing &lt;RECURRENCE&gt; element is replaced. Read-only for the app's
    /// perspective otherwise: this writes the rule, it does not advance the series.
    /// </summary>
    public TodoTask SetRecurrence(int id, SetRecurrenceRequest req)
    {
        var e = FindTaskElement(id) ?? throw new TaskNotFoundException(id);
        EnsureNotLocked(e);
        // Build (and validate) before mutating, so a rejected rule can't leave a half-applied change.
        var element = RecurrenceFormat.Build(req);

        var now = _clock.Now;
        foreach (var existing in e.Elements("RECURRENCE").ToList()) existing.Remove();
        e.Add(element);
        Touch(e, now);
        TouchRoot(now);
        return Project(e);
    }

    /// <summary>
    /// Removes a task's recurrence rule (its &lt;RECURRENCE&gt; element). A no-op — the task is returned
    /// unchanged and the document left clean — when the task doesn't recur.
    /// </summary>
    public TodoTask ClearRecurrence(int id)
    {
        var e = FindTaskElement(id) ?? throw new TaskNotFoundException(id);
        EnsureNotLocked(e);
        var existing = e.Elements("RECURRENCE").ToList();
        if (existing.Count == 0) return Project(e);

        var now = _clock.Now;
        foreach (var r in existing) r.Remove();
        Touch(e, now);
        TouchRoot(now);
        return Project(e);
    }

    // ---- Helpers -----------------------------------------------------------

    private XElement? FindTaskElement(int id) =>
        _root.Descendants("TASK").FirstOrDefault(t => (int?)t.Attribute("ID") == id);

    /// <summary>The set of all task IDs in the document, used to weed out stale dependencies on read.</summary>
    private HashSet<int> AllTaskIds()
    {
        var ids = new HashSet<int>();
        foreach (var t in _root.Descendants("TASK"))
            if ((int?)t.Attribute("ID") is int v && v > 0) ids.Add(v);
        return ids;
    }

    /// <summary>The &lt;DEPENDS&gt; elements on a task whose local body matches the given ID (normally 0 or 1).</summary>
    private static IReadOnlyList<XElement> DependsElements(XElement task, int dependsOnId) =>
        task.Elements("DEPENDS").Where(d =>
            int.TryParse(d.Value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)
            && x == dependsOnId).ToList();

    /// <summary>
    /// Removes any local &lt;DEPENDS&gt; on the remaining tasks that point at one of the given (just
    /// deleted) IDs, stamping each task whose dependencies actually changed. Mirrors ToDoList's
    /// <c>RemoveOrphanTaskLocalDependencies</c>. Cross-tasklist references never match (non-integer body).
    /// </summary>
    private void PruneLocalDependenciesOn(ISet<int> removedIds, DateTime now)
    {
        foreach (var task in _root.Descendants("TASK"))
        {
            var stale = task.Elements("DEPENDS")
                .Where(d => int.TryParse(d.Value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)
                    && removedIds.Contains(x))
                .ToList();
            if (stale.Count == 0) continue;
            foreach (var d in stale) d.Remove();
            Touch(task, now);
        }
    }

    /// <summary>True when a task element is locked (read-only) in ToDoList.</summary>
    private static bool IsTaskLocked(XElement e) => (string?)e.Attribute("LOCK") == "1";

    /// <summary>Refuses to mutate a task the user has deliberately locked in ToDoList.</summary>
    private static void EnsureNotLocked(XElement e)
    {
        if (IsTaskLocked(e))
            throw new TaskLockedException((int?)e.Attribute("ID") ?? 0);
    }

    /// <summary>
    /// Refuses to restructure a task whose immediate parent is locked. ToDoList won't let you move
    /// or delete a child out of a locked parent (only the immediate parent is checked, matching
    /// its <c>SelectionHasLockedParent</c>). Editing a child's own attributes stays allowed unless
    /// the child itself is locked.
    /// </summary>
    private static void EnsureParentNotLocked(XElement e)
    {
        if (e.Parent is { } parent && parent.Name.LocalName == "TASK" && IsTaskLocked(parent))
            throw new TaskLockedException((int?)parent.Attribute("ID") ?? 0);
    }

    private int AllocateId()
    {
        var next = (int?)_root.Attribute("NEXTUNIQUEID");
        if (next is null or < 1)
        {
            var max = _root.Descendants("TASK").Select(t => (int?)t.Attribute("ID") ?? 0).DefaultIfEmpty(0).Max();
            next = max + 1;
        }
        _root.SetAttributeValue("NEXTUNIQUEID", next.Value + 1);
        return next.Value;
    }

    private void Renumber() => RenumberChildren(_root, null);

    private static void RenumberChildren(XElement parent, string? parentPos)
    {
        var i = 0;
        foreach (var t in parent.Elements("TASK"))
        {
            var oneBased = i + 1;
            var posString = parentPos is null ? oneBased.ToString() : $"{parentPos}.{oneBased}";
            t.SetAttributeValue("POS", i);
            t.SetAttributeValue("POSSTRING", posString);
            RenumberChildren(t, posString);
            i++;
        }
    }

    private void SetComments(XElement e, string text, CommentContentFormat format)
    {
        // Rewrite every comment representation from scratch: drop the legacy attribute form and any
        // existing rich payload, then re-emit per the requested format.
        e.SetAttributeValue("COMMENTS", null);
        e.Element("CUSTOMCOMMENTS")?.Remove();

        var child = e.Element("COMMENTS");
        if (string.IsNullOrEmpty(text))
        {
            child?.Remove();
            e.SetAttributeValue("COMMENTSTYPE", null);
            return;
        }
        if (child is null)
        {
            child = new XElement("COMMENTS");
            e.Add(child);
        }
        // <COMMENTS> always holds the plain-text mirror; non-plain formats also store the rich
        // source in <CUSTOMCOMMENTS> (base64 of UTF-16LE), exactly as ToDoList's content controls do.
        child.Value = CommentFormat.ToPlainMirror(format, text);
        e.SetAttributeValue("COMMENTSTYPE", CommentFormat.ToCommentsType(format));
        if (format != CommentContentFormat.Plain)
            child.AddAfterSelf(new XElement("CUSTOMCOMMENTS", CommentFormat.EncodeCustomComments(text)));
    }

    /// <summary>
    /// Writes a multi-value field as repeated child elements, replacing whatever was there. ToDoList
    /// always emits these as child elements — even a single value (its <c>SetTaskArray</c> uses
    /// <c>XIT_ELEMENT</c>) — and de-duplicates case-insensitively on add, so this mirrors both. When
    /// <paramref name="trim"/> is false the values are written verbatim — used for file links, whose
    /// paths must not be normalised (ToDoList does not trim array items either).
    /// </summary>
    private static void SetMulti(XElement e, string attrName, string childName, IReadOnlyList<string> values, bool trim = true)
    {
        // Clear both representations first: the legacy single-value attribute form (which ToDoList
        // still reads) and any existing child elements, so a replace can't leave a stale value behind.
        e.SetAttributeValue(attrName, null);
        foreach (var c in e.Elements(childName).ToList()) c.Remove();

        foreach (var v in values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => trim ? v.Trim() : v)
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            e.Add(new XElement(childName, v));
        }
    }

    private void SetDueDate(XElement e, DateTime due)
    {
        SetOaDate(e, "DUEDATE", due);
        e.SetAttributeValue("DUEDATESTRING", FormatStamp(due));
    }

    private void SetStartDate(XElement e, DateTime start)
    {
        SetOaDate(e, "STARTDATE", start);
        e.SetAttributeValue("STARTDATESTRING", FormatStamp(start));
    }

    private static void SetStatus(XElement e, string status) =>
        e.SetAttributeValue("STATUS", TrimToNull(status));

    private static void SetExternalId(XElement e, string externalId) =>
        e.SetAttributeValue("EXTERNALID", TrimToNull(externalId));

    private static void SetVersion(XElement e, string version) =>
        e.SetAttributeValue("VERSION", TrimToNull(version));

    /// <summary>Writes a time amount (clamped to ≥ 0) and its unit code.</summary>
    private static void SetTime(XElement e, string valueName, string unitName, double value, TimeUnit unit)
    {
        e.SetAttributeValue(valueName, TimeUnits.Format(Math.Max(0, value)));
        e.SetAttributeValue(unitName, TimeUnits.ToFileCode(unit).ToString());
    }

    /// <summary>
    /// Applies an update to a time pair: clear removes both; a value sets the amount (keeping the
    /// existing unit unless one is given); a unit alone re-labels an existing amount.
    /// </summary>
    private static void UpdateTime(
        XElement e, string valueName, string unitName, bool clear, double? value, TimeUnit? unit)
    {
        if (clear)
        {
            e.SetAttributeValue(valueName, null);
            e.SetAttributeValue(unitName, null);
        }
        else if (value is double v)
        {
            SetTime(e, valueName, unitName, v, unit ?? ReadTimeUnit(e, unitName));
        }
        else if (unit is TimeUnit u && ReadTime(e, valueName) is not null)
        {
            // Only re-label when there's an actual amount; a 0/unset value reads as "no time".
            e.SetAttributeValue(unitName, TimeUnits.ToFileCode(u).ToString());
        }
    }

    private static void SetAllocatedBy(XElement e, string allocatedBy) =>
        e.SetAttributeValue("ALLOCATEDBY", TrimToNull(allocatedBy));

    /// <summary>
    /// Checks a set of custom-field assignments and encodes each value for its field's type, without
    /// mutating anything. Throws on the first field that is undefined on the list, is a calculation,
    /// or carries a value that doesn't fit its type, so <see cref="AddTask"/> and
    /// <see cref="UpdateTask"/> can bail out before touching the document.
    /// </summary>
    private IReadOnlyList<CustomAttributeFormat.PreparedCustomField> PrepareCustomFields(
        IReadOnlyList<CustomFieldSet>? fields)
    {
        if (fields is null || fields.Count == 0)
        {
            return Array.Empty<CustomAttributeFormat.PreparedCustomField>();
        }
        var defs = CustomAttributeFormat.DefinitionMap(_root);
        return fields.Select(f => CustomAttributeFormat.Prepare(f.Id, f.Value, defs)).ToList();
    }

    private static void SetFlag(XElement e, bool flag) =>
        e.SetAttributeValue("FLAG", flag ? "1" : null);

    private static void SetOaDate(XElement e, string name, DateTime value) =>
        e.SetAttributeValue(name, value.ToOADate().ToString("0.00000000", CultureInfo.InvariantCulture));

    private void Touch(XElement e, DateTime now)
    {
        SetOaDate(e, "LASTMOD", now);
        e.SetAttributeValue("LASTMODSTRING", FormatStamp(now));
        e.SetAttributeValue("LASTMODBY", ModifiedBy);
    }

    private void TouchRoot(DateTime now)
    {
        SetOaDate(_root, "LASTMOD", now);
        _root.SetAttributeValue("LASTMODSTRING", FormatStamp(now));
        // Every successful mutation funnels through here; the no-op delete returns earlier.
        IsDirty = true;
    }

    private static int ClampScale(int v) => Math.Clamp(v, 0, 10);

    private static string FormatStamp(DateTime dt) =>
        dt.ToString("d/M/yyyy h:mm tt", CultureInfo.InvariantCulture);
}
