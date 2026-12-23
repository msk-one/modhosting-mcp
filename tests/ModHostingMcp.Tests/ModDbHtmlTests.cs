using HtmlAgilityPack;
using ModHostingMcp.Adapters.ModDb;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ModDbHtmlTests
{
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "a", "span", "div", "video", "source", "iframe", "object", "param", "code", "pre", "embed",
        "img", "br", "acronym", "strong", "h2", "h3", "em", "del", "u", "blockquote", "ol", "ul", "li",
        "sub", "sup", "center", "hr",
    };

    [Fact]
    public void Headings_MapToModDbSet()
    {
        var html = ModDbHtml.FromMarkdown("# A\n## B\n### C\n#### D");
        Assert.Contains("<strong>A</strong>", html);
        Assert.Contains("<h2>B</h2>", html);
        Assert.Contains("<h3>C</h3>", html);
        Assert.Contains("<strong>D</strong>", html);
        Assert.DoesNotContain("<h1", html);
        Assert.DoesNotContain("<h4", html);
        Assert.DoesNotContain("id=", html);
    }

    [Fact]
    public void Lists_Links_Emphasis_Code_Blockquote_Rule()
    {
        var html = ModDbHtml.FromMarkdown(
            "- one\n- two\n\n1. first\n2. second\n\n[site](https://example.com)\n\n**b** *i* `c`\n\n```\nblock\n```\n\n> quote\n\n---\n");
        Assert.Contains("<ul>", html);
        Assert.Contains("<ol>", html);
        Assert.Contains("<li>one</li>", html);
        Assert.Contains("<a href=\"https://example.com\">site</a>", html);
        Assert.Contains("<strong>b</strong>", html);
        Assert.Contains("<em>i</em>", html);
        Assert.Contains("<code>c</code>", html);
        Assert.Contains("<pre>", html);
        Assert.Contains("<blockquote>", html);
        Assert.Contains("<hr />", html);
    }

    [Fact]
    public void Images_KeepSrcAndAlt()
    {
        var html = ModDbHtml.FromMarkdown("![shot](https://example.com/a.png)");
        Assert.Contains("<img", html);
        Assert.Contains("src=\"https://example.com/a.png\"", html);
        Assert.Contains("alt=\"shot\"", html);
    }

    [Fact]
    public void RawHtml_IsEscaped()
    {
        var html = ModDbHtml.FromMarkdown("<script>alert(1)</script>");
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public void Output_UsesOnlyAllowedTags()
    {
        var md = "# T\n\n## H\n\n##### Five\n\n###### Six\n\n~~gone~~ ==mark== text^up^\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n- [x] done\n- item\n\n![i](https://e.com/i.png)\n\n[l](https://e.com)\n\n> q\n\n```\ncode\n```\n\n<div onclick=\"x\">raw</div>\n\nterm[^1]\n\n[^1]: note\n";
        var doc = new HtmlDocument();
        doc.LoadHtml(ModDbHtml.FromMarkdown(md));
        var bad = doc.DocumentNode.Descendants().Where(n => n.NodeType == HtmlNodeType.Element && !Allowed.Contains(n.Name)).Select(n => n.Name).ToList();
        Assert.Empty(bad);
        foreach (var a in doc.DocumentNode.Descendants("a"))
            Assert.All(a.Attributes.Select(x => x.Name), n => Assert.Contains(n, new[] { "name", "href", "target", "title", "rel", "class", "style" }));
        foreach (var img in doc.DocumentNode.Descendants("img"))
            Assert.All(img.Attributes.Select(x => x.Name), n => Assert.Contains(n, new[] { "src", "alt", "title", "width", "height", "class", "align", "style" }));
        foreach (var n in doc.DocumentNode.Descendants().Where(n => n.NodeType == HtmlNodeType.Element && n.Name is not ("a" or "img")))
            Assert.DoesNotContain(n.Attributes, x => x.Name is "id" or "onclick");
    }

    [Fact]
    public void PlainText_StripsMarkupAndCutsAtWord()
    {
        var text = ModDbHtml.PlainText("# Title\n\nSome **bold** text and a [link](https://example.com) here.\n\n- item", 30);
        Assert.Equal("Title Some bold text and a", text);
        Assert.True(text.Length <= 30);
        Assert.DoesNotContain("*", text);
        Assert.False(text.EndsWith(' '));
    }

    [Fact]
    public void PlainText_ShortInputIsKeptWhole_AndLongFirstWordIsCutAtLimit()
    {
        Assert.Equal("Hello world", ModDbHtml.PlainText("Hello   \n\n world", 100));
        Assert.Equal("abcde", ModDbHtml.PlainText("abcdefghij klm", 5));
        Assert.Equal("", ModDbHtml.PlainText("", 10));
    }

    [Theory]
    [InlineData("[x](javascript:alert(1))")]
    [InlineData("[x](JaVaScRiPt:alert(1))")]
    [InlineData("[x](&#106;avascript:alert(1))")]
    [InlineData("[x](data:text/html,hi)")]
    [InlineData("<javascript:alert(1)>")]
    [InlineData("[x](java\tscript:alert(1))")]
    [InlineData("[x](vbscript:msgbox(1))")]
    public void HostileLinks_AreUnwrapped(string md)
    {
        var html = ModDbHtml.FromMarkdown(md);
        Assert.DoesNotContain("<a", html);
        Assert.DoesNotContain("href", html);
    }

    [Theory]
    [InlineData("![i](javascript:alert(1))")]
    [InlineData("![i](data:image/svg+xml,x)")]
    [InlineData("![i](&#106;avascript:alert(1))")]
    [InlineData("![i](mailto:a@b.c)")]
    public void HostileImages_AreDropped(string md)
    {
        var html = ModDbHtml.FromMarkdown(md);
        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("src=", html);
    }

    [Fact]
    public void HostileLink_KeepsItsText()
    {
        Assert.Contains("click", ModDbHtml.FromMarkdown("[click](javascript:alert(1))"));
    }

    [Fact]
    public void SafeUrls_PassThrough()
    {
        Assert.Contains("href=\"https://example.com/a\"", ModDbHtml.FromMarkdown("[x](https://example.com/a)"));
        Assert.Contains("href=\"http://example.com\"", ModDbHtml.FromMarkdown("[x](http://example.com)"));
        Assert.Contains("href=\"mailto:a@b.c\"", ModDbHtml.FromMarkdown("[x](mailto:a@b.c)"));
        Assert.Contains("href=\"/mods/x\"", ModDbHtml.FromMarkdown("[x](/mods/x)"));
        Assert.Contains("href=\"#top\"", ModDbHtml.FromMarkdown("[x](#top)"));
        Assert.Contains("src=\"https://e.com/i.png\"", ModDbHtml.FromMarkdown("![i](https://e.com/i.png)"));
    }

    [Fact]
    public void RawHtmlTags_FindsBlockAndInlineTags()
    {
        Assert.Equal(["<h2>", "<p>", "<strong>"], ModDbHtml.RawHtmlTags("<h2>Title</h2>\n<p>Some <strong>bold</strong> text.</p>"));
        Assert.Equal(["<span>"], ModDbHtml.RawHtmlTags("Plain text with <span>one</span> inline tag."));
    }

    [Fact]
    public void RawHtmlTags_IgnoresCodeAutolinksAndPlainText()
    {
        Assert.Empty(ModDbHtml.RawHtmlTags("Use `<br>` here.\n\n```\n<p>code</p>\n```\n\nSee <https://example.test> and 3 < 4."));
    }

    [Fact]
    public void ImageCount_CountsMarkdownImagesOnly()
    {
        Assert.Equal(2, ModDbHtml.ImageCount("![a](https://x.test/a.jpg)\n\nText [link](https://x.test) and ![b](https://x.test/b.png)"));
        Assert.Equal(0, ModDbHtml.ImageCount("No images, just a [link](https://x.test)."));
    }

    [Fact]
    public void TextLines_GivesOneLinePerBlockWithEntitiesDecoded()
    {
        var lines = ModDbHtml.TextLines("<h2>Title</h2>\n<p>Fish &amp; chips</p><ul><li>One</li><li>Two   words</li></ul>");
        Assert.Equal(["Title", "Fish & chips", "One", "Two words"], lines);
    }

    [Fact]
    public void SameText_IgnoresMarkupDifferences()
    {
        Assert.True(ModDbHtml.SameText("<p>Hello <strong>world</strong></p>", "<p>Hello world</p>\n"));
        Assert.False(ModDbHtml.SameText("<p>Hello world</p>", "<p>Hello there</p>"));
    }

    [Fact]
    public void SameContent_SeesChangedLinksAndImages()
    {
        Assert.False(ModDbHtml.SameContent(
            "<p><a href=\"https://old.test/file\">Download</a></p>",
            "<p><a href=\"https://new.test/file\">Download</a></p>"));
        Assert.False(ModDbHtml.SameContent(
            "<p>Shot</p><p><img src=\"https://x.test/a.jpg\" alt=\"Shot\" /></p>",
            "<p>Shot</p><p><img src=\"https://x.test/b.jpg\" alt=\"Shot\" /></p>"));
    }

    [Fact]
    public void SameContent_IgnoresMarkupModDbMayRewrite()
    {
        Assert.True(ModDbHtml.SameContent(
            "<p><a href=\"https://x.test/?a=1&b=2\">Link</a> and <img src=\"https://x.test/a.jpg\" /></p>",
            "<p>\n<a rel=\"nofollow\" class=\"ext\" href=\" https://x.test/?a=1&amp;b=2 \">Link</a>  and <img alt=\"\" src=\"https://x.test/a.jpg\"></p>"));
    }

    [Fact]
    public void TextDiff_ListsRemovedAndAddedLinesInOrder()
    {
        var diff = TextDiff.Lines(["a", "b", "c"], ["a", "c", "d"]);
        Assert.False(diff.Equivalent);
        Assert.Equal(1, diff.LinesRemoved);
        Assert.Equal(1, diff.LinesAdded);
        Assert.Equal(["- b", "+ d"], diff.Lines);

        Assert.True(TextDiff.Lines(["same"], ["same"]).Equivalent);
        var big = TextDiff.Lines([], Enumerable.Range(0, 10).Select(i => i.ToString()).ToList(), maxLines: 3);
        Assert.True(big.Truncated);
        Assert.Equal(3, big.Lines.Count);
        Assert.Equal(10, big.LinesAdded);
    }

    [Fact]
    public void ChallengeMessage_SaysWhatToDo()
    {
        var message = ModDbChallenge.Message(403, "https://www.moddb.com/mods/x");
        Assert.Contains("does not bypass CAPTCHA", message);
        Assert.Contains("cloud and datacenter", message);
        Assert.Contains("home or office connection", message);
    }

    [Theory]
    [InlineData("<p>Links are all https://, so they work.</p>", true)]
    [InlineData("<p>Links start with <strong>https://</strong> now.</p>", true)]
    [InlineData("<p>It ends with http://</p>", true)]
    [InlineData("<p>See https://docs.example.test/page, or http://localhost:80.</p>", false)]
    [InlineData("<p>Links use https now.</p>", false)]
    [InlineData("<p>Type <code>https://</code> first.</p>", false)]
    [InlineData("<p><a href=\"https://example.test\">https://</a></p>", false)]
    public void HasLinkStartWithNoAddress_FindsBareSchemesInVisibleText(string html, bool expected) =>
        Assert.Equal(expected, ModDbHtml.HasLinkStartWithNoAddress(html));
}
