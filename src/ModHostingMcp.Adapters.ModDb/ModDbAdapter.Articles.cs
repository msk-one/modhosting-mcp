using System.Text.Json;
using System.Text.RegularExpressions;
using ModHostingMcp.Core.Models;

namespace ModHostingMcp.Adapters.ModDb;

/// <summary>Edits a news article that is already on ModDB.</summary>
public sealed partial class ModDbAdapter
{
    /// <summary>
    /// The controls an article's edit form has on the live site, files aside (read on 2026-12-23). It differs from
    /// the add form: no release date fields, and the address (nameid) is there. As in <see cref="ModFormExpectedFields"/>,
    /// a control that was not found stops the edit, because posting without it would clear that field.
    /// </summary>
    private static readonly string[] ArticleFormExpectedFields =
    [
        "formhash", "platformstemp", "type", "subtype", "meta", "tags", "nameid", "name", "summary", "description",
        "links[]", "articles"
    ];

    /// <summary>A links[] value that names a mod, such as "Some Mod (Some Game)|mods100".</summary>
    [GeneratedRegex(@"\|mods\d+$")]
    private static partial Regex ModLinkRegex();

    private async Task<SiteActionResult> UpdateNewsArticleAsync(JsonElement parameters, bool dryRun, CancellationToken ct)
    {
        const string action = "update_news_article";
        var slug = RequireParam(parameters, "mod_slug");
        var article = RequireParam(parameters, "article_slug");
        var descriptionPath = Blank(GetOptionalParam(parameters, "description_path"));
        var givenSummary = Blank(GetOptionalParam(parameters, "summary"));
        var expected = Blank(GetOptionalParam(parameters, "expected_form_sha256"))?.ToLowerInvariant();
        if (descriptionPath is null && givenSummary is null)
        {
            throw new ArgumentException("Nothing to update: pass 'description_path' or 'summary'.");
        }

        var pageUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/news/{Uri.EscapeDataString(article)}";
        var editUrl = $"{pageUrl}/edit";

        SiteActionResult Result(bool success, string text, IReadOnlyList<string> warnings, object? data = null) => new()
        {
            Site = SiteId,
            Action = action,
            Success = success,
            DryRun = dryRun,
            Summary = text,
            Data = data is null ? null : JsonSerializer.SerializeToElement(data),
            Warnings = warnings
        };

        if (!dryRun && expected is null)
        {
            return Result(false,
                "expected_form_sha256 is required for a live update. Do a dry run first (dry_run=true), review the changes, and pass its form_sha256.", []);
        }

        var cookie = _credentials.GetSecret(ModDbOptions.SessionCookieEnvVar);
        if (cookie is null)
        {
            return Result(false,
                $"Editing a ModDB article needs a signed-in session. Set {ModDbOptions.SessionCookieEnvVar} to the freeman cookie from your browser.", []);
        }

        return await GuardWriteAsync(async () =>
        {
            var (session, member) = await OpenSessionAsync(cookie, ct);
            var form = await LoadFormAsync(session, editUrl, ArticleFormName, $"edit the article {article}", ct);
            var roundTrip = form.RoundTripValues();
            CheckArticleForm(form, roundTrip, article);

            var fingerprint = form.Fingerprint();
            if (!dryRun && !string.Equals(fingerprint, expected, StringComparison.Ordinal))
            {
                return Result(false,
                    $"Not updated: the article's edit form changed since the dry run (expected {expected}, found {fingerprint}). " +
                    "Someone edited the article on the website. Run a new dry run, review the changes and pass its form_sha256.",
                    [], new { form_sha256 = fingerprint });
            }

            string Current(string field) => form.Fields.FirstOrDefault(f => f.Name == field)?.Values.FirstOrDefault() ?? string.Empty;

            var problems = new List<string>();
            var markdown = descriptionPath is null ? null : await ReadDescriptionAsync(descriptionPath, action, problems, ct);
            var description = markdown is null ? null : ModDbHtml.FromMarkdown(markdown);

            // update_changelog cuts the summary from the article text, so a summary that still matches the current
            // text is cut again from the new one. A summary written by hand stays unless a new one is passed.
            var summary = givenSummary;
            if (summary is null && markdown is not null && IsCutFromText(Current("summary"), Current("description")))
            {
                summary = ModDbHtml.PlainText(markdown, TextRange(form, "summary", ArticleSummaryMaxLength).Max);
            }

            if (summary is not null)
            {
                CheckText(form, "summary", summary, ArticleSummaryMaxLength, problems);
            }

            if (givenSummary is not null)
            {
                CheckLinkStarts("summary", System.Net.WebUtility.HtmlEncode(givenSummary), problems);
            }

            ThrowIfProblems(problems);

            var overrides = new List<KeyValuePair<string, string>>();
            foreach (var (field, after) in new[] { ("description", description), ("summary", summary) })
            {
                if (after is not null && !string.Equals(Current(field), after, StringComparison.Ordinal))
                {
                    overrides.Add(new(field, after));
                }
            }

            var title = Current("name");
            var fields = string.Join(" and ", overrides.Select(o => o.Key));
            var posted = WithOverrides(roundTrip, overrides);
            var data = new
            {
                mod_slug = slug,
                article_slug = article,
                web_url = pageUrl,
                form_sha256 = fingerprint,
                changes = overrides.Select(o => new { field = o.Key, before = Preview(Current(o.Key)), after = Preview(o.Value) }).ToList(),
                description_diff = description is null ? null : DiffData(TextDiff.Lines(
                    ModDbHtml.TextLines(Current("description")), ModDbHtml.TextLines(description))),
                links = roundTrip.Where(p => p.Key == "links[]").Select(p => p.Value).ToList(),
                round_trip_fields = posted.Select(p => p.Key).ToList()
            };

            if (overrides.Count == 0)
            {
                return Result(true, dryRun
                    ? $"[DRY RUN] Signed in to ModDB as '{member}'. Nothing would change on '{title}': the article already has these values. form_sha256={fingerprint}"
                    : $"Nothing sent: '{title}' already has these values.", [], data);
            }

            if (dryRun)
            {
                return Result(true,
                    $"[DRY RUN] Signed in to ModDB as '{member}'. Would update the {fields} of '{title}' through its edit form and send every other field back unchanged. " +
                    $"To apply, run again with dry_run=false and expected_form_sha256={fingerprint}.", [], data);
            }

            // No logo part is sent, so the article keeps its preview image.
            var outcome = await PostFormAsync(session, form, posted, [], ct);
            var reading = ReadPost(outcome, new PostWording(
                Form: "article edit form",
                NothingDone: "Nothing was changed.",
                Unsure: "The article may or may not have been changed.",
                CheckUrl: pageUrl,
                CheckFor: string.Empty,
                Thing: "change",
                AfterCheck: "; if it changed, start from a new dry run"));
            var warnings = new List<string>();
            if (reading.Failure is { } failure)
            {
                if (outcome.Refused || !await EditSavedAsync(session, editUrl, ArticleFormName, overrides, ct))
                {
                    return Result(false, failure, outcome.Errors, data);
                }

                warnings.Add(
                    "ModDB answered the edit with a page ModHosting MCP does not recognize, but the edit form read back " +
                    $"afterwards holds the new {fields}, so the update counts as saved.");
            }

            if (reading.AwaitingWarning is { } awaiting)
            {
                warnings.Add(awaiting);
            }

            return Result(true, $"Updated the {fields} of '{title}' on ModDB as '{member}': {pageUrl}", warnings, data);
        }, (text, details) => Result(false, text, details));
    }

    /// <summary>Stops when the form lacks a field the post must send back, or no longer links the article to a mod.</summary>
    private static void CheckArticleForm(ModDbForm form, IReadOnlyList<KeyValuePair<string, string>> roundTrip, string article)
    {
        var missing = ArticleFormExpectedFields.Where(name => form.Fields.All(f => f.Name != name)).ToList();
        if (missing.Count > 0)
        {
            throw new ModDbWriteException(
                $"Nothing was sent to ModDB. The edit form for the article '{article}' is missing fields that the update must send back unchanged: " +
                $"{string.Join(", ", missing)}. ModDB may have changed the page; posting without them would clear those fields.",
                missing);
        }

        if (!roundTrip.Any(p => p.Key == "links[]" && ModLinkRegex().IsMatch(p.Value)))
        {
            throw new ModDbWriteException(
                $"Nothing was sent to ModDB. The edit form does not show the article '{article}' as linked to a mod, " +
                "so saving it could take the article off the mod's page. Check its links on the website.");
        }
    }

    /// <summary>True when a summary is the start of the article's text, the way update_changelog makes it.</summary>
    private static bool IsCutFromText(string summary, string descriptionHtml)
    {
        static string Collapse(IEnumerable<string> parts) =>
            string.Join(' ', parts.SelectMany(p => p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

        var start = Collapse([summary]);
        return start.Length > 0 && Collapse(ModDbHtml.TextLines(descriptionHtml)).StartsWith(start, StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads a Markdown description file for a ModDB form. Adds a problem and returns null when the file is
    /// missing or empty, has HTML tags, or has a link start ModDB would turn into an empty link.
    /// </summary>
    private static async Task<string?> ReadDescriptionAsync(string path, string action, List<string> problems, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            problems.Add($"The description file '{full}' does not exist.");
            return null;
        }

        var markdown = await File.ReadAllTextAsync(full, ct);
        if (string.IsNullOrWhiteSpace(markdown))
        {
            problems.Add($"The description file '{full}' is empty.");
            return null;
        }

        if (HtmlInMarkdown(full, markdown, action) is { } html)
        {
            problems.Add(html);
            return null;
        }

        CheckLinkStarts("description", ModDbHtml.FromMarkdown(markdown), problems);
        return markdown;
    }

    /// <summary>Adds a problem when the text has "https://" or "http://" with no address after it.</summary>
    private static void CheckLinkStarts(string label, string html, List<string> problems)
    {
        if (ModDbHtml.HasLinkStartWithNoAddress(html))
        {
            problems.Add(
                $"The {label} has 'https://' or 'http://' with no address after it. ModDB turns that into an empty link, " +
                "so the words disappear from the page. Write 'https' without the slashes.");
        }
    }
}
