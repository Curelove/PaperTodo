using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace PaperTodo;

public enum PaperExportFormat
{
    Markdown,
    Html
}

public enum PaperExportScope
{
    CurrentPaper,
    AllNotes,
    AllTodos,
    AllPapers
}

/// <summary>
/// Exports individual papers to Markdown / self-contained HTML (with inline base64 note images)
/// and batch scopes to UTF-8 ZIP archives.
/// </summary>
public static partial class PaperExporter
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    [GeneratedRegex(@"^i:([A-Za-z0-9_-]+)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ImageLineRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\((https?://[^)\s]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex InlineLinkRegex();

    [GeneratedRegex(@"`([^`]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\*\*([^*]+)\*\*", RegexOptions.CultureInvariant)]
    private static partial Regex BoldRegex();

    [GeneratedRegex(@"~~([^~]+)~~", RegexOptions.CultureInvariant)]
    private static partial Regex StrikeRegex();

    [GeneratedRegex(@"(?<!\*)\*([^*]+)\*(?!\*)", RegexOptions.CultureInvariant)]
    private static partial Regex ItalicRegex();

    public static string SuggestedFileName(
        PaperExportScope scope,
        PaperExportFormat format,
        PaperData? currentPaper,
        Func<PaperData, string> titleResolver)
    {
        var ext = format == PaperExportFormat.Html ? "html" : "md";
        if (scope == PaperExportScope.CurrentPaper && currentPaper != null)
        {
            var baseName = SanitizeFileName(titleResolver(currentPaper));
            return $"{baseName}.{ext}";
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmm");
        var scopeSlug = scope switch
        {
            PaperExportScope.AllNotes => "PaperTodo-Notes",
            PaperExportScope.AllTodos => "PaperTodo-Todos",
            _ => "PaperTodo-All"
        };
        return $"{scopeSlug}-{ext}-{stamp}.zip";
    }

    public static void ExportSinglePaper(
        PaperData paper,
        PaperExportFormat format,
        string filePath,
        Func<PaperData, string> titleResolver,
        NoteImageStore? imageStore)
    {
        var title = titleResolver(paper);
        var output = format == PaperExportFormat.Html
            ? RenderPaperHtml(paper, title, imageStore)
            : RenderPaperMarkdown(paper, title);

        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(filePath, output, Utf8NoBom);
    }

    public static int ExportBatchZip(
        IEnumerable<PaperData> papers,
        PaperExportFormat format,
        string zipPath,
        Func<PaperData, string> titleResolver,
        NoteImageStore? imageStore)
    {
        var list = papers.ToList();
        if (list.Count == 0)
        {
            return 0;
        }

        var dir = Path.GetDirectoryName(zipPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var ext = format == PaperExportFormat.Html ? ".html" : ".md";
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tempZip = zipPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempZip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
            {
                for (var i = 0; i < list.Count; i++)
                {
                    var paper = list[i];
                    var title = titleResolver(paper);
                    var folder = paper.Type == PaperTypes.Todo ? "todos" : "notes";
                    var safeName = SanitizeFileName(title);
                    var entryName = UniqueEntryName(usedNames, $"{folder}/{safeName}{ext}");
                    var content = format == PaperExportFormat.Html
                        ? RenderPaperHtml(paper, title, imageStore)
                        : RenderPaperMarkdown(paper, title);

                    var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                    using var entryStream = entry.Open();
                    var bytes = Utf8NoBom.GetBytes(content);
                    entryStream.Write(bytes, 0, bytes.Length);
                }
            }

            File.Move(tempZip, zipPath, overwrite: true);
            return list.Count;
        }
        catch
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            throw;
        }
    }

    public static string RenderPaperMarkdown(PaperData paper, string resolvedTitle)
    {
        var sb = new StringBuilder();
        var title = string.IsNullOrWhiteSpace(resolvedTitle) ? "Untitled" : resolvedTitle.Trim();
        var tag = PaperTitles.CleanTag(paper.Tag);

        sb.Append("# ").AppendLine(title);
        if (!string.IsNullOrEmpty(tag))
        {
            sb.Append("> #").AppendLine(tag);
        }

        sb.AppendLine();
        if (paper.Type == PaperTypes.Todo)
        {
            foreach (var item in paper.Items.OrderBy(x => x.Order))
            {
                var mark = item.Done ? "x" : " ";
                var text = (item.Text ?? "").Replace("\r\n", "\n").Replace("\n", "  \n  ");
                sb.Append("- [").Append(mark).Append("] ").AppendLine(text);
            }
        }
        else
        {
            var body = MarkdownImageReferences.StripRenderMarkers(paper.Content ?? "");
            sb.Append(body);
            if (!body.EndsWith('\n'))
            {
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    public static string RenderPaperHtml(PaperData paper, string resolvedTitle, NoteImageStore? imageStore)
    {
        var title = string.IsNullOrWhiteSpace(resolvedTitle) ? "PaperTodo" : resolvedTitle.Trim();
        var tag = PaperTitles.CleanTag(paper.Tag);
        var bodyHtml = paper.Type == PaperTypes.Todo
            ? RenderTodoBodyHtml(paper)
            : RenderNoteBodyHtml(paper.Content ?? "", imageStore);

        var encodedTitle = WebUtility.HtmlEncode(title);
        var tagBadge = string.IsNullOrEmpty(tag)
            ? ""
            : $"<span class=\"tag\">{WebUtility.HtmlEncode(tag)}</span>";
        var typeBadge = paper.Type == PaperTypes.Todo ? "Todo" : "Note";

        return $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="UTF-8" />
<meta name="viewport" content="width=device-width, initial-scale=1.0" />
<title>{{encodedTitle}} · PaperTodo</title>
<style>
  :root {
    --bg: #F6F0E4;
    --paper: #FFFBF2;
    --border: #E2D5BE;
    --ink: #2E2620;
    --muted: #7C6E60;
    --accent: #9A6633;
    --code-bg: rgba(122, 92, 58, 0.09);
  }
  @media (prefers-color-scheme: dark) {
    :root {
      --bg: #171513;
      --paper: #221F1C;
      --border: #3B352E;
      --ink: #EFE8DC;
      --muted: #A99C8E;
      --accent: #D79C5B;
      --code-bg: rgba(255, 240, 220, 0.08);
    }
  }
  * { box-sizing: border-box; }
  body {
    margin: 0;
    padding: 28px 16px 48px;
    background: var(--bg);
    color: var(--ink);
    font: 15px/1.7 -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", "Microsoft YaHei", sans-serif;
  }
  article {
    max-width: 780px;
    margin: 0 auto;
    background: var(--paper);
    border: 1px solid var(--border);
    border-radius: 14px;
    padding: 26px 28px;
    box-shadow: 0 10px 30px rgba(40, 28, 16, 0.08);
  }
  header {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 10px;
    padding-bottom: 14px;
    margin-bottom: 18px;
    border-bottom: 1px solid var(--border);
  }
  header h1 { margin: 0; font-size: 21px; line-height: 1.3; }
  .badge, .tag {
    font-size: 12px;
    padding: 2px 9px;
    border-radius: 999px;
    border: 1px solid var(--border);
    color: var(--muted);
  }
  .tag { color: var(--accent); border-color: var(--accent); }
  h1, h2, h3, h4 { margin: 1.1em 0 0.45em; line-height: 1.35; }
  p { margin: 0.55em 0; white-space: pre-wrap; word-break: break-word; }
  blockquote {
    margin: 0.75em 0;
    padding: 6px 14px;
    border-left: 3px solid var(--accent);
    color: var(--muted);
    background: var(--code-bg);
    border-radius: 0 8px 8px 0;
  }
  pre {
    margin: 0.8em 0;
    padding: 12px 14px;
    background: var(--code-bg);
    border: 1px solid var(--border);
    border-radius: 10px;
    overflow-x: auto;
    font: 13px/1.55 ui-monospace, SFMono-Regular, Consolas, monospace;
  }
  code {
    padding: 1px 5px;
    border-radius: 5px;
    background: var(--code-bg);
    font-family: ui-monospace, SFMono-Regular, Consolas, monospace;
    font-size: 0.92em;
  }
  pre code { padding: 0; background: none; }
  ul.todo-list { list-style: none; padding: 0; margin: 0; }
  ul.todo-list li {
    display: flex;
    align-items: flex-start;
    gap: 10px;
    padding: 7px 2px;
    border-bottom: 1px dashed var(--border);
  }
  ul.todo-list li:last-child { border-bottom: none; }
  ul.todo-list li.done span { text-decoration: line-through; color: var(--muted); }
  figure { margin: 1em 0; }
  figure img { max-width: 100%; border-radius: 8px; border: 1px solid var(--border); display: block; }
  a { color: var(--accent); }
  hr { border: none; border-top: 1px solid var(--border); margin: 1.2em 0; }
</style>
</head>
<body>
<article>
  <header>
    <h1>{{encodedTitle}}</h1>
    <span class="badge">{{typeBadge}}</span>
    {{tagBadge}}
  </header>
  <main>
{{bodyHtml}}
  </main>
</article>
</body>
</html>
""";
    }

    private static string RenderTodoBodyHtml(PaperData paper)
    {
        var sb = new StringBuilder();
        sb.AppendLine("    <ul class=\"todo-list\">");
        foreach (var item in paper.Items.OrderBy(x => x.Order))
        {
            var cls = item.Done ? " class=\"done\"" : "";
            var mark = item.Done ? "☑" : "☐";
            var text = WebUtility.HtmlEncode(item.Text ?? "").Replace("\r\n", "<br/>").Replace("\n", "<br/>");
            sb.Append("      <li").Append(cls).Append("><strong>").Append(mark).Append("</strong><span>").Append(text).AppendLine("</span></li>");
        }

        sb.AppendLine("    </ul>");
        return sb.ToString();
    }

    private static string RenderNoteBodyHtml(string rawContent, NoteImageStore? imageStore)
    {
        var content = MarkdownImageReferences.StripRenderMarkers(rawContent).Replace("\r\n", "\n");
        var lines = content.Split('\n');
        var sb = new StringBuilder();
        var inCode = false;
        var inList = false;

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                if (!inCode)
                {
                    sb.Append("<pre><code>");
                    inCode = true;
                }
                else
                {
                    sb.AppendLine("</code></pre>");
                    inCode = false;
                }

                continue;
            }

            if (inCode)
            {
                sb.AppendLine(WebUtility.HtmlEncode(line));
                continue;
            }

            var imgMatch = ImageLineRegex().Match(trimmed);
            if (imgMatch.Success)
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                var imageId = imgMatch.Groups[1].Value;
                if (imageStore != null && imageStore.TryReadImageBytes(imageId, out var asset, out var bytes))
                {
                    var b64 = Convert.ToBase64String(bytes);
                    var mime = string.IsNullOrWhiteSpace(asset.Mime) ? "image/png" : asset.Mime;
                    sb.Append("<figure><img src=\"data:")
                        .Append(WebUtility.HtmlEncode(mime))
                        .Append(";base64,")
                        .Append(b64)
                        .Append("\" alt=\"")
                        .Append(WebUtility.HtmlEncode(imageId))
                        .AppendLine("\" /></figure>");
                }
                else
                {
                    sb.Append("<p><code>i:").Append(WebUtility.HtmlEncode(imageId)).AppendLine("</code></p>");
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                continue;
            }

            if (trimmed is "---" or "***" or "___")
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                sb.AppendLine("<hr />");
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                sb.Append("<h3>").Append(FormatInlineHtml(trimmed[4..])).AppendLine("</h3>");
                continue;
            }

            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                sb.Append("<h2>").Append(FormatInlineHtml(trimmed[3..])).AppendLine("</h2>");
                continue;
            }

            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                sb.Append("<h1>").Append(FormatInlineHtml(trimmed[2..])).AppendLine("</h1>");
                continue;
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                sb.Append("<blockquote>").Append(FormatInlineHtml(trimmed[2..])).AppendLine("</blockquote>");
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                if (!inList) { sb.AppendLine("<ul>"); inList = true; }
                sb.Append("<li>").Append(FormatInlineHtml(trimmed[2..])).AppendLine("</li>");
                continue;
            }

            if (inList) { sb.AppendLine("</ul>"); inList = false; }
            sb.Append("<p>").Append(FormatInlineHtml(line)).AppendLine("</p>");
        }

        if (inCode) sb.AppendLine("</code></pre>");
        if (inList) sb.AppendLine("</ul>");
        return sb.ToString();
    }

    private static string FormatInlineHtml(string raw)
    {
        var encoded = WebUtility.HtmlEncode(raw);
        encoded = InlineCodeRegex().Replace(encoded, "<code>$1</code>");
        encoded = InlineLinkRegex().Replace(encoded, "<a href=\"$2\" target=\"_blank\" rel=\"noopener noreferrer\">$1</a>");
        encoded = BoldRegex().Replace(encoded, "<strong>$1</strong>");
        encoded = StrikeRegex().Replace(encoded, "<del>$1</del>");
        encoded = ItalicRegex().Replace(encoded, "<em>$1</em>");
        return encoded;
    }

    private static string SanitizeFileName(string name)
    {
        var cleaned = (name ?? "").Trim();
        if (string.IsNullOrEmpty(cleaned))
        {
            return "Paper";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(cleaned.Length);
        foreach (var ch in cleaned)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }

        var result = sb.ToString().Trim('.', ' ');
        if (result.Length > 48)
        {
            result = result[..48].TrimEnd('.', ' ');
        }

        return string.IsNullOrEmpty(result) ? "Paper" : result;
    }

    private static string UniqueEntryName(HashSet<string> used, string desired)
    {
        if (used.Add(desired))
        {
            return desired;
        }

        var ext = Path.GetExtension(desired);
        var prefix = desired[..^ext.Length];
        for (var n = 2; n < 9999; n++)
        {
            var candidate = $"{prefix}_{n}{ext}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }

        return $"{prefix}_{Guid.NewGuid():N}{ext}";
    }
}
