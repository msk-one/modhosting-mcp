using System.Net;
using System.Text;
using HtmlAgilityPack;
using Markdig;
using Markdig.Syntax;

namespace ModHostingMcp.Adapters.ModDb;

/// <summary>Turns Markdown into the HTML subset that ModDB's TinyMCE editor keeps.</summary>
public static class ModDbHtml
{
    private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "a", "span", "div", "video", "source", "iframe", "object", "param", "code", "pre", "embed",
        "img", "br", "acronym", "strong", "h2", "h3", "em", "del", "u", "blockquote", "ol", "ul", "li",
        "sub", "sup", "center", "hr",
    };

    private static readonly string[] AnchorAttributes = ["name", "href", "target", "title", "rel", "class", "style"];
    private static readonly string[] ImageAttributes = ["src", "alt", "title", "width", "height", "class", "align", "style"];

    private static readonly HashSet<string> StrongHeadings = new(StringComparer.OrdinalIgnoreCase) { "h1", "h4", "h5", "h6" };

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseEmphasisExtras()
        .UseAutoLinks()
        .Build();

    public static string FromMarkdown(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return string.Empty;

        var doc = new HtmlDocument();
        doc.LoadHtml(Markdown.ToHtml(markdown, Pipeline));
        Clean(doc.DocumentNode);

        var sb = new StringBuilder();
        foreach (var child in doc.DocumentNode.ChildNodes) Write(child, sb);
        return sb.ToString().Trim();
    }

    public static string PlainText(string markdown, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(markdown) || maxLength <= 0) return string.Empty;

        var doc = new HtmlDocument();
        doc.LoadHtml(Markdown.ToHtml(markdown, Pipeline));
        var text = WebUtility.HtmlDecode(BlockText(doc.DocumentNode));
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length <= maxLength) return collapsed;

        // Cut at the last space within the limit so no word is split.
        var cut = collapsed.LastIndexOf(' ', maxLength);
        if (cut <= 0) return collapsed[..maxLength];
        return collapsed[..cut].TrimEnd();
    }

    /// <summary>
    /// Names the raw HTML tags in Markdown, outside code spans and code blocks, in the order they first appear.
    /// <see cref="FromMarkdown"/> turns HTML off, so a tag here would reach ModDB as visible text.
    /// </summary>
    public static IReadOnlyList<string> RawHtmlTags(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return [];

        var html = new List<string>();
        var document = Markdown.Parse(markdown, new MarkdownPipelineBuilder().UseEmphasisExtras().UseAutoLinks().Build());
        foreach (var node in document.Descendants())
        {
            switch (node)
            {
                case Markdig.Syntax.HtmlBlock block:
                    html.Add(block.Lines.ToString());
                    break;
                case Markdig.Syntax.Inlines.HtmlInline inline:
                    html.Add(inline.Tag);
                    break;
            }
        }

        return html
            .SelectMany(h => System.Text.RegularExpressions.Regex.Matches(h, @"</?([A-Za-z][A-Za-z0-9]*)").Select(m => m.Groups[1].Value.ToLowerInvariant()))
            .Distinct(StringComparer.Ordinal)
            .Select(name => $"<{name}>")
            .ToList();
    }

    /// <summary>
    /// True when the visible text has "https://" or "http://" with no address after it. ModDB makes a link of it
    /// when it shows the page, and since the link has no address the words disappear. Text already inside a link
    /// or in code is left out.
    /// </summary>
    public static bool HasLinkStartWithNoAddress(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return false;

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return doc.DocumentNode.Descendants()
            .Where(n => n.NodeType == HtmlNodeType.Text && !n.Ancestors().Any(a => a.Name is "a" or "code" or "pre"))
            .Any(n => System.Text.RegularExpressions.Regex.IsMatch(
                WebUtility.HtmlDecode(n.InnerText), @"\bhttps?://(?![\p{L}\p{N}\[])", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    }

    /// <summary>Counts the images a Markdown text links, as ModDB counts them in a news article.</summary>
    public static int ImageCount(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return 0;
        var document = Markdown.Parse(markdown, Pipeline);
        return document.Descendants<Markdig.Syntax.Inlines.LinkInline>().Count(link => link.IsImage);
    }

    /// <summary>
    /// The readable text of an HTML description, one line per block, with entities decoded and spaces collapsed.
    /// Used to show a description change as lines and to check a page after an edit, where ModDB may rewrite
    /// the markup but keeps the text.
    /// </summary>
    public static IReadOnlyList<string> TextLines(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return [];

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var sb = new StringBuilder();
        foreach (var n in doc.DocumentNode.DescendantsAndSelf())
        {
            if (n.NodeType == HtmlNodeType.Text) sb.Append(n.InnerText);
            else if (n.NodeType == HtmlNodeType.Element && n.Name is "p" or "li" or "h2" or "h3" or "br" or "hr" or "pre" or "blockquote" or "div") sb.Append('\n');
        }

        return WebUtility.HtmlDecode(sb.ToString())
            .Split('\n')
            .Select(line => string.Join(' ', line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(line => line.Length > 0)
            .ToList();
    }

    /// <summary>True when two HTML descriptions read the same, whatever their markup.</summary>
    public static bool SameText(string a, string b) => TextLines(a).SequenceEqual(TextLines(b), StringComparer.Ordinal);

    /// <summary>
    /// The link and image addresses of an HTML description, in document order, entity-decoded and trimmed:
    /// "a " plus each href and "img " plus each src. Other attributes are left out, so markup ModDB adds or
    /// reorders (rel, class, quoting) does not count as a change.
    /// </summary>
    public static IReadOnlyList<string> Targets(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return [];

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return doc.DocumentNode.Descendants()
            .Where(n => n.NodeType == HtmlNodeType.Element && n.Name is "a" or "img")
            .Select(n => (n.Name, Value: n.GetAttributeValue(n.Name == "a" ? "href" : "src", null)))
            .Where(t => t.Value is not null)
            .Select(t => $"{t.Name} {WebUtility.HtmlDecode(t.Value!).Trim()}")
            .ToList();
    }

    /// <summary>
    /// True when two HTML descriptions have the same text and the same link and image addresses, whatever
    /// their markup. Used to confirm an edit was saved, where a text-only check would miss a changed link or image.
    /// </summary>
    public static bool SameContent(string a, string b) =>
        SameText(a, b) && Targets(a).SequenceEqual(Targets(b), StringComparer.Ordinal);

    // Text of a node with a space between elements so words from neighbouring blocks do not fuse.
    private static string BlockText(HtmlNode node)
    {
        var sb = new StringBuilder();
        foreach (var n in node.DescendantsAndSelf())
        {
            if (n.NodeType == HtmlNodeType.Text) sb.Append(n.InnerText);
            else if (n.NodeType == HtmlNodeType.Element && n.Name is not ("strong" or "em" or "code" or "a" or "del" or "span")) sb.Append(' ');
        }
        return sb.ToString();
    }

    private static void Clean(HtmlNode parent)
    {
        foreach (var child in parent.ChildNodes.ToList())
        {
            if (child.NodeType != HtmlNodeType.Element) continue;
            Clean(child);

            if (StrongHeadings.Contains(child.Name))
            {
                var strong = HtmlNode.CreateNode("<strong></strong>");
                foreach (var c in child.ChildNodes.ToList()) strong.AppendChild(c);
                parent.ReplaceChild(strong, child);
                // The heading was a block; keep a line break so the next block does not run on.
                parent.InsertAfter(HtmlNode.CreateNode("<br>"), strong);
            }
            else if (!AllowedTags.Contains(child.Name)
                || (child.Name.Equals("a", StringComparison.OrdinalIgnoreCase) && !IsSafeUrl(child.GetAttributeValue("href", null), allowMailto: true) && child.Attributes.Contains("href"))
                || (child.Name.Equals("img", StringComparison.OrdinalIgnoreCase) && !IsSafeUrl(child.GetAttributeValue("src", null), allowMailto: false)))
            {
                if (child.Name.Equals("img", StringComparison.OrdinalIgnoreCase))
                {
                    parent.RemoveChild(child);
                    continue;
                }
                // Drop the element, keep its content.
                foreach (var c in child.ChildNodes.ToList()) parent.InsertBefore(c, child);
                parent.RemoveChild(child);
            }
            else
            {
                var keep = child.Name.ToLowerInvariant() switch
                {
                    "a" => AnchorAttributes,
                    "img" => ImageAttributes,
                    _ => Array.Empty<string>(),
                };
                foreach (var attr in child.Attributes.ToList())
                    if (!keep.Contains(attr.Name, StringComparer.OrdinalIgnoreCase)) attr.Remove();
            }
        }
    }

    // Entity-decode, trim and strip control characters (browsers ignore tabs and newlines inside a scheme),
    // then allow only http, https, mailto (links), relative URLs and fragments.
    private static bool IsSafeUrl(string? raw, bool allowMailto)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var url = new string(WebUtility.HtmlDecode(raw).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (url.Length == 0) return false;
        var colon = url.IndexOf(':');
        if (colon < 0) return true;
        var scheme = url[..colon];
        if (!System.Text.RegularExpressions.Regex.IsMatch(scheme, "^[A-Za-z][A-Za-z0-9+.-]*$")) return true;
        return scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || (allowMailto && scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase));
    }

    private static void Write(HtmlNode node, StringBuilder sb)
    {
        switch (node.NodeType)
        {
            case HtmlNodeType.Text:
                sb.Append(((HtmlTextNode)node).Text);
                break;
            case HtmlNodeType.Element:
                sb.Append('<').Append(node.Name);
                foreach (var a in node.Attributes)
                    sb.Append(' ').Append(a.Name).Append("=\"").Append((a.Value ?? string.Empty).Replace("\"", "&quot;")).Append('"');
                if (node.Name is "br" or "hr" or "img")
                {
                    sb.Append(" />");
                    break;
                }
                sb.Append('>');
                foreach (var c in node.ChildNodes) Write(c, sb);
                sb.Append("</").Append(node.Name).Append('>');
                break;
        }
    }
}
