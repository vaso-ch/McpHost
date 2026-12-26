using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using McpHost.Core.Settings;

namespace McpHost.Core.Word;

internal sealed class WordDomainException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal sealed record WordDocumentInfo(string DocumentId, string Name, string? FullName, bool Saved,
    bool ReadOnly, bool Visible, string DocumentRevision, int CharacterCount, int SectionCount,
    int TableCount, int CommentCount, int RevisionCount);
internal sealed record WordAnchor(string DocumentId, int StoryType, int RangeStart, int RangeEnd,
    string TextHash, string ContextBefore, string ContextAfter, string[] HeadingPath);
internal sealed record WordBlock(string BlockId, string Type, int Level, string Title, string Style,
    WordAnchor Anchor, int CharacterCount, int ParagraphCount);
internal sealed record WordRangeData(WordAnchor Anchor, string Text, int TotalChars, bool Truncated);
internal sealed record WordSearchHit(WordAnchor Anchor, string Snippet);
internal sealed record WordTableInfo(string TableId, WordAnchor Anchor, int Rows, int Columns, string Preview);
internal sealed record WordCommentInfo(string CommentId, WordAnchor Anchor, string Author, string Text, string Date);
internal sealed record WordRevisionInfo(string RevisionId, WordAnchor Anchor, string Author, string Type, string Text);
internal sealed record WordEditInspection(WordDocumentInfo Document, WordAnchor Anchor, string OldText);
internal sealed record WordWrite(WordAnchor Anchor, string NewText, string OldText);
internal sealed record WordWriteResult(int RangeStart, int RangeEnd, string Text, string TextHash);
internal sealed record WordCommitResult(WordDocumentInfo Document, WordWriteResult[] Results);

/// <summary>Converts every Word COM result to plain data before leaving its STA.</summary>
internal sealed class WordComBackend(WordStaDispatcher dispatcher)
{
    private readonly string _session = Guid.NewGuid().ToString("N");
    private const int MainStory = 1;
    private const int OutlineLimit = 2000;

    public Task<WordDocumentInfo[]> ListDocumentsAsync(bool includeHidden, CancellationToken token) =>
        dispatcher.InvokeAsync(() => WithApplication(app =>
        {
            dynamic documents = app.Documents;
            try
            {
                var result = new List<WordDocumentInfo>();
                for (var i = 1; i <= (int)documents.Count; i++)
                {
                    dynamic document = documents.Item(i);
                    try
                    {
                        var info = Describe((object)document);
                        if (includeHidden || info.Visible) result.Add(info);
                    }
                    finally { Release(document); }
                }
                return result.ToArray();
            }
            finally { Release(documents); }
        }), token);

    public Task<(WordDocumentInfo Document, WordBlock[] Outline, int? NextOffset)> OutlineAsync(string documentId,
        int maxDepth, int offset, CancellationToken token) => dispatcher.InvokeAsync(() =>
        WithDocument<(WordDocumentInfo Document, WordBlock[] Outline, int? NextOffset)>(documentId, document =>
        {
            dynamic paragraphs = document.Paragraphs;
            try
            {
                var count = (int)paragraphs.Count;
                var blocks = new List<WordBlock>();
                var path = new string[9];
                var end = Math.Min(count, offset + OutlineLimit);
                for (var i = offset + 1; i <= end; i++)
                {
                    dynamic paragraph = paragraphs.Item(i);
                    try
                    {
                        var level = (int)paragraph.OutlineLevel;
                        if (level is < 1 or > 9 || level > maxDepth) continue;
                        dynamic range = paragraph.Range;
                        try
                        {
                            var start = (int)range.Start;
                            var finish = (int)range.End;
                            var title = Clean((string)range.Text, 160);
                            if (title.Length == 0) continue;
                            path[level - 1] = title;
                            for (var j = level; j < path.Length; j++) path[j] = "";
                            var headingPath = path.Take(level).Where(value => value.Length != 0).ToArray();
                            var anchor = Anchor((object)document, start, finish, headingPath);
                            dynamic style = paragraph.Style;
                            try
                            {
                                blocks.Add(new("blk_" + Hash(anchor.DocumentId + "|" + start + "|" + finish + "|" + anchor.TextHash), "heading", level, title,
                                    (string)style.NameLocal, anchor, finish - start, 1));
                            }
                            finally { Release(style); }
                        }
                        finally { Release(range); }
                    }
                    finally { Release(paragraph); }
                }
                return (Describe((object)document), blocks.ToArray(), count > end ? end : null);
            }
            finally { Release(paragraphs); }
        }), token);

    public Task<WordRangeData> ReadRangeAsync(WordAnchor requested, int maxChars, CancellationToken token) =>
        dispatcher.InvokeAsync(() => WithDocument<WordRangeData>(requested.DocumentId, document =>
        {
            var anchor = Resolve((object)document, requested);
            dynamic range = document.Range(anchor.RangeStart, anchor.RangeEnd);
            try
            {
                var total = anchor.RangeEnd - anchor.RangeStart;
                if (total > maxChars)
                {
                    dynamic page = document.Range(anchor.RangeStart, anchor.RangeStart + maxChars);
                    try { return new(anchor, (string)page.Text, total, true); }
                    finally { Release(page); }
                }
                return new(anchor, (string)range.Text, total, false);
            }
            finally { Release(range); }
        }), token);

    public Task<(WordDocumentInfo Document, WordTableInfo[] Tables, int? NextOffset)> ListTablesAsync(
        string documentId, int offset, int pageSize, CancellationToken token) => dispatcher.InvokeAsync(() =>
        WithDocument<(WordDocumentInfo Document, WordTableInfo[] Tables, int? NextOffset)>(documentId, document =>
        {
            dynamic tables = document.Tables;
            try
            {
                var count = (int)tables.Count;
                var result = new List<WordTableInfo>();
                for (var i = offset + 1; i <= Math.Min(count, offset + pageSize); i++)
                {
                    dynamic table = tables.Item(i);
                    try
                    {
                        dynamic range = table.Range;
                        try
                        {
                            var start = (int)range.Start; var end = (int)range.End;
                            result.Add(new(TableId((object)document, start), Anchor((object)document, start, end, []),
                                (int)table.Rows.Count, (int)table.Columns.Count, Clean((string)range.Text, 160)));
                        }
                        finally { Release(range); }
                    }
                    finally { Release(table); }
                }
                return (Describe((object)document), result.ToArray(), offset + pageSize < count ? offset + pageSize : null);
            }
            finally { Release(tables); }
        }), token);

    public Task<(WordDocumentInfo Document, WordTableInfo Table, string[][] Rows, bool Truncated)> GetTableAsync(
        string documentId, string tableId, int rowFrom, int rowCount, CancellationToken token) => dispatcher.InvokeAsync(() =>
        WithDocument<(WordDocumentInfo Document, WordTableInfo Table, string[][] Rows, bool Truncated)>(documentId, document =>
        {
            dynamic tables = document.Tables;
            try
            {
                for (var i = 1; i <= (int)tables.Count; i++)
                {
                    dynamic table = tables.Item(i);
                    try
                    {
                        dynamic range = table.Range;
                        try
                        {
                            var start = (int)range.Start;
                            if (TableId((object)document, start) != tableId) continue;
                            var end = (int)range.End;
                            var text = (string)range.Text;
                            if (text.Length > 200_000) throw new WordDomainException("RANGE_TOO_LARGE", "Request a smaller table or section.");
                            var parsed = text.Split("\r\a", StringSplitOptions.None)
                                .Where(cell => cell.Length != 0).ToArray();
                            var columns = Math.Max(1, (int)table.Columns.Count);
                            var rows = parsed.Chunk(columns).Skip(rowFrom).Take(rowCount).ToArray();
                            var info = new WordTableInfo(tableId, Anchor((object)document, start, end, []),
                                (int)table.Rows.Count, columns, Clean(text, 160));
                            return (Describe((object)document), info, rows, rowFrom + rowCount < (int)table.Rows.Count);
                        }
                        finally { Release(range); }
                    }
                    finally { Release(table); }
                }
                throw new WordDomainException("ANCHOR_NOT_FOUND", "The table is no longer in the document.");
            }
            finally { Release(tables); }
        }), token);

    public Task<(WordDocumentInfo Document, WordCommentInfo[] Comments, bool Truncated)> CommentsAsync(
        string documentId, CancellationToken token) => dispatcher.InvokeAsync(() =>
        WithDocument<(WordDocumentInfo Document, WordCommentInfo[] Comments, bool Truncated)>(documentId, document =>
        {
            dynamic comments = document.Comments;
            try
            {
                var count = (int)comments.Count;
                var result = new List<WordCommentInfo>();
                for (var i = 1; i <= Math.Min(count, 500); i++)
                {
                    dynamic comment = comments.Item(i);
                    try
                    {
                        dynamic scope = comment.Scope;
                        dynamic body = comment.Range;
                        try
                        {
                            var anchor = Anchor((object)document, (int)scope.Start, (int)scope.End, []);
                            result.Add(new(CommentId((object)document, (int)scope.Start, i), anchor,
                                (string)comment.Author, Clean((string)body.Text, 1000), Convert.ToString(comment.Date)!));
                        }
                        finally { Release(body); Release(scope); }
                    }
                    finally { Release(comment); }
                }
                return (Describe((object)document), result.ToArray(), count > result.Count);
            }
            finally { Release(comments); }
        }), token);

    public Task<(WordDocumentInfo Document, WordRevisionInfo[] Revisions, bool Truncated)> RevisionsAsync(
        string documentId, CancellationToken token) => dispatcher.InvokeAsync(() =>
        WithDocument<(WordDocumentInfo Document, WordRevisionInfo[] Revisions, bool Truncated)>(documentId, document =>
        {
            dynamic revisions = document.Revisions;
            try
            {
                var count = (int)revisions.Count;
                var result = new List<WordRevisionInfo>();
                for (var i = 1; i <= Math.Min(count, 500); i++)
                {
                    dynamic revision = revisions.Item(i);
                    try
                    {
                        dynamic range = revision.Range;
                        try
                        {
                            var start = (int)range.Start;
                            result.Add(new("rev_" + Hash(DocumentId((object)document) + "|" + start + "|" + i),
                                Anchor((object)document, start, (int)range.End, []),
                                (string)revision.Author, Convert.ToString(revision.Type)!, Clean((string)range.Text, 1000)));
                        }
                        finally { Release(range); }
                    }
                    finally { Release(revision); }
                }
                return (Describe((object)document), result.ToArray(), count > result.Count);
            }
            finally { Release(revisions); }
        }), token);

    public Task<(WordDocumentInfo Document, WordSearchHit[] Hits, bool Truncated)> SearchAsync(
        string documentId, string query, bool matchCase, bool wholeWord, bool wildcards, int maxItems,
        CancellationToken token) => dispatcher.InvokeAsync(() =>
        WithDocument<(WordDocumentInfo Document, WordSearchHit[] Hits, bool Truncated)>(documentId, document =>
        {
            dynamic content = document.Content;
            try
            {
                var documentEnd = (int)content.End;
                dynamic scan = document.Range((int)content.Start, documentEnd);
                try
                {
                    var result = new List<WordSearchHit>();
                    var hasMore = false;
                    while ((int)scan.Start < documentEnd)
                    {
                        dynamic find = scan.Find;
                        bool found;
                        try
                        {
                            find.ClearFormatting();
                            find.Text = query;
                            find.Forward = true;
                            find.Wrap = 0; // wdFindStop
                            find.MatchCase = matchCase;
                            find.MatchWholeWord = wholeWord;
                            find.MatchWildcards = wildcards;
                            found = (bool)find.Execute();
                        }
                        finally { Release(find); }
                        if (!found) break;
                        var start = (int)scan.Start; var end = (int)scan.End;
                        if (result.Count >= maxItems) { hasMore = true; break; }
                        var anchor = Anchor((object)document, start, end, []);
                        dynamic around = document.Range(Math.Max(0, start - 40), Math.Min(documentEnd, end + 40));
                        try { result.Add(new(anchor, Clean((string)around.Text, 160))); }
                        finally { Release(around); }
                        scan.Start = Math.Max(end, start + 1);
                        scan.End = documentEnd;
                    }
                    return (Describe((object)document), result.ToArray(), hasMore);
                }
                finally { Release(scan); }
            }
            finally { Release(content); }
        }), token);

    public Task<string> SaveCopyAsync(string documentId, string directory, string fileName, CancellationToken token) =>
        dispatcher.InvokeAsync(() => WithDocument<string>(documentId, document =>
        {
            var source = Describe((object)document);
            if (source.FullName is null) throw new WordDomainException("DOCUMENT_NOT_SAVED", "Save the document before making a copy.");
            var extension = Path.GetExtension(source.FullName);
            if (Path.GetExtension(fileName) != extension || fileName != Path.GetFileName(fileName))
                throw new WordDomainException("RANGE_INVALID", "Use a file name with the source document extension.");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, fileName);
            if (File.Exists(path)) throw new WordDomainException("CONFIRMATION_REQUIRED", "A file with this name already exists.");
            document.SaveCopyAs(path);
            StorePermissions.ProtectFile(path);
            return path;
        }), token);

    public Task<WordDocumentInfo> DescribeAsync(string documentId, CancellationToken token) =>
        dispatcher.InvokeAsync(() => WithDocument<WordDocumentInfo>(documentId, document => Describe((object)document)), token);

    public Task<WordEditInspection> InspectEditAsync(WordAnchor requested, CancellationToken token) =>
        dispatcher.InvokeAsync(() => WithDocument<WordEditInspection>(requested.DocumentId, document =>
        {
            var anchor = Resolve((object)document, requested);
            dynamic range = document.Range(anchor.RangeStart, anchor.RangeEnd);
            try
            {
                CheckEditable((object)document, (object)range);
                return new(Describe((object)document), anchor, (string)range.Text);
            }
            finally { Release(range); }
        }), token);

    public Task<WordAnchor> InsertionAnchorAsync(WordAnchor requested, string position, CancellationToken token) =>
        dispatcher.InvokeAsync(() => WithDocument<WordAnchor>(requested.DocumentId, document =>
        {
            var resolved = Resolve((object)document, requested);
            var point = position == "before" ? resolved.RangeStart : resolved.RangeEnd;
            return Anchor((object)document, point, point, resolved.HeadingPath);
        }), token);

    public Task<WordCommitResult> ApplyEditsAsync(string documentId, string expectedRevision,
        IReadOnlyList<WordWrite> writes, CancellationToken token) => dispatcher.InvokeAsync(() =>
        WithDocument<WordCommitResult>(documentId, document =>
        {
            var original = Describe((object)document);
            if (original.DocumentRevision != expectedRevision)
                throw new WordDomainException("DOCUMENT_CHANGED", "The document changed before commit.");
            foreach (var write in writes)
            {
                Resolve((object)document, write.Anchor);
                dynamic range = document.Range(write.Anchor.RangeStart, write.Anchor.RangeEnd);
                try
                {
                    CheckEditable((object)document, (object)range);
                    if ((string)range.Text != write.OldText)
                        throw new WordDomainException("ANCHOR_AMBIGUOUS", "The range text changed after preview.");
                }
                finally { Release(range); }
            }
            dynamic app = document.Application;
            object screenUpdating = app.ScreenUpdating;
            var applied = new List<WordWrite>();
            try
            {
                app.ScreenUpdating = false;
                foreach (var write in writes.OrderByDescending(item => item.Anchor.RangeStart))
                {
                    dynamic range = document.Range(write.Anchor.RangeStart, write.Anchor.RangeEnd);
                    try
                    {
                        applied.Add(write); // Word may mutate a range before throwing.
                        range.Text = write.NewText;
                        dynamic actual = document.Range(write.Anchor.RangeStart, write.Anchor.RangeStart + write.NewText.Length);
                        try
                        {
                            if ((string)actual.Text != write.NewText)
                                throw new WordDomainException("COMMIT_FAILED", "Word did not retain the requested text.");
                        }
                        finally { Release(actual); }
                    }
                    finally { Release(range); }
                }
                var results = new List<WordWriteResult>();
                foreach (var write in writes)
                {
                    var shift = writes.Where(other => other.Anchor.RangeStart < write.Anchor.RangeStart)
                        .Sum(other => other.NewText.Length - other.OldText.Length);
                    var start = write.Anchor.RangeStart + shift;
                    dynamic range = document.Range(start, start + write.NewText.Length);
                    try
                    {
                        var actual = (string)range.Text;
                        if (actual != write.NewText)
                            throw new WordDomainException("COMMIT_FAILED", "The final text differs after applying the edit session.");
                        results.Add(new(start, start + actual.Length, actual, Hash(actual)));
                    }
                    finally { Release(range); }
                }
                return new(Describe((object)document), results.ToArray());
            }
            catch (Exception error)
            {
                var failed = new List<string>();
                foreach (var write in applied.AsEnumerable().Reverse())
                {
                    try
                    {
                        dynamic range = document.Range(write.Anchor.RangeStart,
                            write.Anchor.RangeStart + write.NewText.Length);
                        try { range.Text = write.OldText; }
                        finally { Release(range); }
                    }
                    catch (Exception) { failed.Add(write.Anchor.RangeStart.ToString()); }
                }
                if (failed.Count != 0)
                    throw new WordDomainException("PARTIAL_COMMIT", "Could not restore ranges at " + string.Join(", ", failed));
                throw new WordDomainException("COMMIT_FAILED", "The edit failed and applied ranges were restored: " + error.Message);
            }
            finally
            {
                app.ScreenUpdating = screenUpdating;
                // WithApplication owns the application RCW.
            }
        }), token);

    private WordAnchor Resolve(dynamic document, WordAnchor requested)
    {
        if (requested.StoryType != MainStory) throw new WordDomainException("ANCHOR_NOT_FOUND", "Only main-story anchors are supported.");
        dynamic content = document.Content;
        try
        {
            if (requested.RangeStart < (int)content.Start || requested.RangeEnd > (int)content.End ||
                requested.RangeStart > requested.RangeEnd)
                throw new WordDomainException("ANCHOR_NOT_FOUND", "The range no longer exists.");
        }
        finally { Release(content); }
        var current = Anchor((object)document, requested.RangeStart, requested.RangeEnd, requested.HeadingPath);
        if (current.TextHash != requested.TextHash || current.ContextBefore != requested.ContextBefore ||
            current.ContextAfter != requested.ContextAfter)
            throw new WordDomainException("ANCHOR_AMBIGUOUS", "The anchored text or its context changed.");
        return current;
    }

    private static void CheckEditable(dynamic document, dynamic range)
    {
        if ((bool)document.ReadOnly || (int)document.ProtectionType != -1)
            throw new WordDomainException("DOCUMENT_PROTECTED", "The document cannot be edited.");
        if ((bool)document.TrackRevisions)
            throw new WordDomainException("DOCUMENT_PROTECTED", "Turn off Track Changes explicitly before using plain-text edits.");
        var text = (string)range.Text;
        if (text.Length > 10000 || text.Any(character => char.IsControl(character) && character != '\t'))
            throw new WordDomainException("RANGE_TOO_LARGE", "Edit only plain text within one paragraph, up to 10000 characters.");
        dynamic fields = range.Fields;
        dynamic tables = range.Tables;
        dynamic controls = range.ContentControls;
        dynamic revisions = range.Revisions;
        dynamic bookmarks = range.Bookmarks;
        try
        {
            if ((int)fields.Count != 0 || (int)tables.Count != 0 || (int)controls.Count != 0 ||
                (int)revisions.Count != 0 || (int)bookmarks.Count != 0)
                throw new WordDomainException("CONTENT_CONTROL_LOCKED", "The range contains a structured Word object.");
        }
        finally { Release(bookmarks); Release(revisions); Release(controls); Release(tables); Release(fields); }
    }

    private WordAnchor Anchor(dynamic document, int start, int end, string[] headingPath)
    {
        dynamic text = document.Range(start, end);
        dynamic before = document.Range(Math.Max(0, start - 40), start);
        dynamic content = document.Content;
        try
        {
            dynamic after = document.Range(end, Math.Min((int)content.End, end + 40));
            try { return new(DocumentId((object)document), MainStory, start, end,
                Hash((string)text.Text), (string)before.Text, (string)after.Text, headingPath); }
            finally { Release(after); }
        }
        finally { Release(content); Release(before); Release(text); }
    }

    private T WithApplication<T>(Func<dynamic, T> action)
    {
        object? instance = null;
        try
        {
            var hr = CLSIDFromProgID("Word.Application", out var clsid);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            hr = GetActiveObject(ref clsid, IntPtr.Zero, out instance);
            if (hr < 0) throw new WordDomainException("WORD_NOT_RUNNING", "Open classic Microsoft Word first.");
            return action((dynamic)instance);
        }
        finally { Release(instance); }
    }

    private T WithDocument<T>(string id, Func<dynamic, T> action) => WithApplication(app =>
    {
        dynamic documents = app.Documents;
        try
        {
            for (var i = 1; i <= (int)documents.Count; i++)
            {
                dynamic document = documents.Item(i);
                try { if (DocumentId((object)document) == id) return action(document); }
                finally { Release(document); }
            }
            throw new WordDomainException("DOCUMENT_NOT_FOUND", "The document is no longer open.");
        }
        finally { Release(documents); }
    });

    private WordDocumentInfo Describe(dynamic document)
    {
        var name = (string)document.Name;
        var fullName = (string)document.FullName;
        dynamic content = document.Content;
        dynamic sections = document.Sections;
        dynamic tables = document.Tables;
        dynamic comments = document.Comments;
        dynamic revisions = document.Revisions;
        dynamic windows = document.Windows;
        try
        {
            var visible = false;
            for (var i = 1; i <= (int)windows.Count; i++)
            {
                dynamic window = windows.Item(i);
                try { if ((bool)window.Visible) visible = true; }
                finally { Release(window); }
            }
            var saved = (bool)document.Saved;
            var end = (int)content.End;
            var sectionCount = (int)sections.Count;
            var tableCount = (int)tables.Count;
            var commentCount = (int)comments.Count;
            var revisionCount = (int)revisions.Count;
            var stamp = File.Exists(fullName) ? File.GetLastWriteTimeUtc(fullName).Ticks.ToString() : "unsaved";
            var id = DocumentId((object)document);
            return new(id, name, File.Exists(fullName) ? fullName : null, saved, (bool)document.ReadOnly,
                visible, Hash($"{id}|{stamp}|{saved}|{end}|{sectionCount}|{tableCount}|{commentCount}|{revisionCount}"),
                end, sectionCount, tableCount, commentCount, revisionCount);
        }
        finally { Release(windows); Release(revisions); Release(comments); Release(tables); Release(sections); Release(content); }
    }

    private string DocumentId(dynamic document)
    {
        var path = (string)document.FullName;
        return "doc_" + Hash(File.Exists(path) ? Path.GetFullPath(path).ToUpperInvariant() : _session + "|" + (string)document.Name);
    }
    private string TableId(dynamic document, int start) => "tbl_" + Hash(DocumentId((object)document) + "|" + start);
    private string CommentId(dynamic document, int start, int index) => "cmt_" + Hash(DocumentId((object)document) + "|" + start + "|" + index);
    private static string Clean(string text, int limit) => new(text.Replace('\r', ' ').Replace('\a', ' ').Trim().Take(limit).ToArray());
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24];
    private static void Release(object? value)
    { if (OperatingSystem.IsWindows() && value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int CLSIDFromProgID(string progId, out Guid clsid);
    [DllImport("oleaut32.dll", PreserveSig = true)]
    private static extern int GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.Interface)] out object instance);
}
