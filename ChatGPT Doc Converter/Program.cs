using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

const string ContentTypesXml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Default Extension=\"jpg\" ContentType=\"image/jpeg\"/><Default Extension=\"png\" ContentType=\"image/png\"/><Default Extension=\"gif\" ContentType=\"image/gif\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/><Override PartName=\"/word/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml\"/></Types>";
const string StylesXml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:styles xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii=\"Aptos\" w:hAnsi=\"Aptos\"/><w:sz w:val=\"22\"/></w:rPr></w:rPrDefault><w:pPrDefault><w:pPr><w:spacing w:after=\"120\" w:line=\"276\" w:lineRule=\"auto\"/></w:pPr></w:pPrDefault></w:docDefaults><w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/></w:style><w:style w:type=\"paragraph\" w:styleId=\"Heading1\"><w:name w:val=\"heading 1\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/><w:rPr><w:b/><w:color w:val=\"315F48\"/><w:sz w:val=\"34\"/></w:rPr></w:style><w:style w:type=\"paragraph\" w:styleId=\"Heading2\"><w:name w:val=\"heading 2\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/><w:rPr><w:b/><w:color w:val=\"315F48\"/><w:sz w:val=\"28\"/></w:rPr></w:style><w:style w:type=\"paragraph\" w:styleId=\"Heading3\"><w:name w:val=\"heading 3\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/><w:rPr><w:b/><w:sz w:val=\"24\"/></w:rPr></w:style><w:style w:type=\"paragraph\" w:styleId=\"Heading4\"><w:name w:val=\"heading 4\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/><w:rPr><w:b/><w:i/></w:rPr></w:style><w:style w:type=\"paragraph\" w:styleId=\"Speaker\"><w:name w:val=\"Speaker\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:rPr><w:b/><w:color w:val=\"71816F\"/><w:sz w:val=\"20\"/></w:rPr></w:style></w:styles>";

QuestPDF.Settings.License = LicenseType.Community;
var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default));
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapPost("/api/import", async (ImportRequest request, CancellationToken cancellationToken) =>
{
    if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
        uri.Host is not ("chatgpt.com" or "www.chatgpt.com" or "chat.openai.com"))
        return Results.BadRequest(new ImportResult(false, "Use a public ChatGPT share link (https://chatgpt.com/share/…).", "", [], 0));

    var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
    var shareIndex = Array.FindLastIndex(segments, segment => segment.Equals("share", StringComparison.OrdinalIgnoreCase));
    if (shareIndex < 0 || shareIndex + 1 >= segments.Length)
        return Results.BadRequest(new ImportResult(false, "That link does not look like a ChatGPT share link. Paste a URL with /share/ in it.", "", [], 0));

    try
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; ChatExport/1.0)");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.Referrer = uri;
        var shareId = Uri.EscapeDataString(segments[shareIndex + 1]);
        using var response = await client.GetAsync(new Uri($"https://chatgpt.com/backend-api/share/{shareId}"), cancellationToken);
        if (!response.IsSuccessStatusCode)
            return Results.BadRequest(new ImportResult(false, "ChatGPT could not open this link. Check that the conversation is shared publicly.", "", [], 0));

        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(payload);
        var title = ExtractTitle(document.RootElement);
        var drafts = ExtractMessages(document.RootElement, request.IncludeInputText);
        if (drafts.Count == 0)
            return Results.BadRequest(new ImportResult(false, "There is no conversation text to include with these settings.", title, [], 0));

        var messages = await MaterializeMessagesAsync(drafts, request.IncludeImages, cancellationToken);
        var imageCount = messages.Sum(message => message.ImageGroups.Sum(group => group.Images.Count));
        return Results.Ok(new ImportResult(true, imageCount > 0 ? $"Conversation imported with {imageCount} image(s)." : "Conversation imported.", title, messages, imageCount));
    }
    catch (TaskCanceledException)
    {
        return Results.BadRequest(new ImportResult(false, "This link took too long to load. Try again in a moment.", "", [], 0));
    }
    catch (HttpRequestException)
    {
        return Results.BadRequest(new ImportResult(false, "Could not reach ChatGPT. Check your connection and try again.", "", [], 0));
    }
    catch (JsonException)
    {
        return Results.BadRequest(new ImportResult(false, "ChatGPT returned conversation data the app could not read.", "", [], 0));
    }
});

app.MapPost("/api/docx", (DocumentRequest request) =>
{
    if (request.Sections.Count == 0) return Results.BadRequest("Add at least one conversation first.");

    using var stream = new MemoryStream();
    using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
    {
        AddEntry(archive, "[Content_Types].xml", ContentTypesXml);
        AddEntry(archive, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");

        var body = new StringBuilder();
        var relationships = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rIdStyles\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
        var imageNumber = 0;

        for (var sectionIndex = 0; sectionIndex < request.Sections.Count; sectionIndex++)
        {
            var section = request.Sections[sectionIndex];
            AppendParagraph(body, section.Title, "Heading1", sectionIndex == 0 ? 0 : Math.Clamp(request.SpacingPoints, 0, 72) * 20, pageBreakBefore: sectionIndex > 0 && request.PageBreakBetweenChats);

            foreach (var message in section.Messages)
            {
                var speaker = message.Role == "user" ? "You" : "ChatGPT";
                AppendParagraph(body, speaker, "Speaker", 100);
                AppendMarkdownWithImages(body, message.Text ?? "", message.ImageGroups ?? [], archive, relationships, ref imageNumber, request.ImageScale);
            }
        }

        relationships.Append("</Relationships>");
        AddEntry(archive, "word/_rels/document.xml.rels", relationships.ToString());
        AddEntry(archive, "word/styles.xml", StylesXml);
        AddEntry(archive, "word/document.xml", DocumentXml(body.ToString()));
    }

    return Results.File(stream.ToArray(), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", SafeFileName(request.FileName) + ".docx");
});

app.MapPost("/api/pdf", (DocumentRequest request) =>
{
    if (request.Sections.Count == 0) return Results.BadRequest("Add at least one conversation first.");

    var pdf = QuestPDF.Fluent.Document.Create(document =>
    {
        document.Page(page =>
        {
            page.Size(PageSizes.Letter);
            page.Margin(0.7f, Unit.Inch);
            page.DefaultTextStyle(style => style.FontFamily("Lato").FontSize(10).FontColor("#292D2A"));
            page.Content().Column(column =>
            {
                for (var sectionIndex = 0; sectionIndex < request.Sections.Count; sectionIndex++)
                {
                    var section = request.Sections[sectionIndex];
                    if (sectionIndex > 0 && request.PageBreakBetweenChats)
                        column.Item().PageBreak();

                    column.Item().PaddingTop(sectionIndex == 0 ? 0 : Math.Clamp(request.SpacingPoints, 0, 72)).Text(section.Title)
                        .FontSize(17).Bold().FontColor("#315F48");

                    foreach (var message in section.Messages)
                    {
                        column.Item().PaddingTop(7).Text(message.Role == "user" ? "You" : "ChatGPT")
                            .FontSize(9).Bold().FontColor("#71816F");
                        AppendPdfMarkdown(column, message.Text ?? "", message.ImageGroups ?? [], request.ImageScale);
                    }
                }
            });
            page.Footer().AlignCenter().Text(text =>
            {
                text.DefaultTextStyle(style => style.FontSize(8).FontColor("#71816F"));
                text.Span("Page ");
                text.CurrentPageNumber();
            });
        });
    }).GeneratePdf();

    return Results.File(pdf, "application/pdf", SafeFileName(request.FileName) + ".pdf");
});

app.MapFallbackToFile("index.html");
app.Run();

static string ExtractTitle(JsonElement root)
{
    if (root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(title.GetString()))
        return title.GetString()!.Trim();
    return "ChatGPT conversation";
}

static List<MessageDraft> ExtractMessages(JsonElement root, bool includeInputText)
{
    var messages = new List<MessageDraft>();
    ReadMessages(root, messages, includeInputText);
    return messages;
}

static void ReadMessages(JsonElement node, List<MessageDraft> messages, bool includeInputText)
{
    if (node.ValueKind == JsonValueKind.Object)
    {
        if (node.TryGetProperty("message", out var nested) && AddMessage(nested, messages, includeInputText)) return;
        if (AddMessage(node, messages, includeInputText)) return;
        foreach (var property in node.EnumerateObject()) ReadMessages(property.Value, messages, includeInputText);
    }
    else if (node.ValueKind == JsonValueKind.Array)
    {
        foreach (var item in node.EnumerateArray()) ReadMessages(item, messages, includeInputText);
    }
}

static bool AddMessage(JsonElement node, List<MessageDraft> messages, bool includeInputText)
{
    if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("author", out var author) ||
        !author.TryGetProperty("role", out var roleValue) || roleValue.ValueKind != JsonValueKind.String ||
        !node.TryGetProperty("content", out var content)) return false;
    var role = roleValue.GetString();
    if (role is not ("user" or "assistant")) return false;
    if (role == "user" && !includeInputText) return true;

    var chunks = new List<string>();
    if (content.ValueKind == JsonValueKind.Object && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
    {
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.String) chunks.Add(part.GetString() ?? "");
            else if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String) chunks.Add(text.GetString() ?? "");
        }
    }
    else if (content.ValueKind == JsonValueKind.Object && content.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
        chunks.Add(text.GetString() ?? "");

    var messageText = string.Join("\n", chunks).Trim();
    var imageUrls = role == "assistant" ? ExtractImageUrls(node) : [];
    var markerIndex = 0;
    messageText = Regex.Replace(messageText, "<\\s*AsyncImage(?:Group)?\\b[^>]*?/?>", _ => $"[[CHATFOLIO_IMAGE_GROUP_{markerIndex++}]]", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    messageText = CleanChatMarkup(messageText);
    var markerCount = markerIndex;
    if (markerCount == 0 && imageUrls.Count > 0)
    {
        markerCount = 1;
        messageText = string.IsNullOrWhiteSpace(messageText) ? "[[CHATFOLIO_IMAGE_GROUP_0]]" : messageText + "\n\n[[CHATFOLIO_IMAGE_GROUP_0]]";
    }
    var groupedUrls = SplitImageUrls(imageUrls, markerCount);
    if (string.IsNullOrWhiteSpace(messageText) && groupedUrls.Count == 0) return true;
    messages.Add(new MessageDraft(role, messageText, groupedUrls));
    return true;
}

static List<List<string>> SplitImageUrls(List<string> urls, int groupCount)
{
    if (groupCount == 0) return [];
    var groups = Enumerable.Range(0, groupCount).Select(_ => new List<string>()).ToList();
    for (var i = 0; i < urls.Count; i++)
        groups[Math.Min(groupCount - 1, i * groupCount / Math.Max(urls.Count, 1))].Add(urls[i]);
    return groups;
}

static List<string> ExtractImageUrls(JsonElement message)
{
    var urls = new List<string>();
    if (!message.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object ||
        !metadata.TryGetProperty("content_references", out var references) || references.ValueKind != JsonValueKind.Array) return urls;

    foreach (var reference in references.EnumerateArray())
    {
        if (!reference.TryGetProperty("safe_urls", out var safeUrls) || safeUrls.ValueKind != JsonValueKind.Array) continue;
        foreach (var item in safeUrls.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Uri.TryCreate(item.GetString(), UriKind.Absolute, out var url) ||
                url.Scheme != "https" || !url.Host.Equals("images.openai.com", StringComparison.OrdinalIgnoreCase)) continue;
            if (!urls.Contains(url.AbsoluteUri, StringComparer.Ordinal)) urls.Add(url.AbsoluteUri);
            if (urls.Count >= 6) return urls;
        }
    }
    return urls;
}

static async Task<List<ImportMessage>> MaterializeMessagesAsync(List<MessageDraft> drafts, bool includeImages, CancellationToken cancellationToken)
{
    using var imageClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(12) };
    imageClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; ChatExport/1.0)");
    var globalImageHashes = new HashSet<string>(StringComparer.Ordinal);
    var remainingImages = 20;
    var messages = new List<ImportMessage>();

    foreach (var draft in drafts)
    {
        var groups = new List<ChatImageGroup>();
        if (includeImages)
        {
            foreach (var urlGroup in draft.ImageUrlGroups)
            {
                var images = new List<ChatImage>();
                foreach (var url in urlGroup)
                {
                    if (remainingImages <= 0) break;
                    var image = await DownloadImageAsync(imageClient, url, cancellationToken);
                    if (image is null) continue;
                    var bytes = Convert.FromBase64String(image.Data);
                    var digest = Convert.ToHexString(SHA256.HashData(bytes));
                    if (!globalImageHashes.Add(digest)) continue;
                    images.Add(image);
                    remainingImages--;
                }
                groups.Add(new ChatImageGroup(images));
            }
        }
        else
        {
            groups.AddRange(draft.ImageUrlGroups.Select(_ => new ChatImageGroup([])));
        }
        messages.Add(new ImportMessage(draft.Role, draft.Text, groups));
    }
    return messages;
}

static async Task<ChatImage?> DownloadImageAsync(HttpClient client, string url, CancellationToken cancellationToken)
{
    try
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > 5_000_000) return null;
        var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        if (type is not ("image/jpeg" or "image/png" or "image/gif")) return null;

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[32_768];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > 5_000_000) return null;
            output.Write(buffer, 0, read);
        }
        var bytes = output.ToArray();
        var dimensions = GetImageDimensions(bytes, type);
        return new ChatImage(Convert.ToBase64String(bytes), type, dimensions.Width, dimensions.Height, "ChatGPT image");
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
    {
        return null;
    }
}

static (int Width, int Height) GetImageDimensions(byte[] data, string type)
{
    if (type == "image/png" && data.Length >= 24)
        return ((int)ReadBigEndianUInt32(data, 16), (int)ReadBigEndianUInt32(data, 20));
    if (type == "image/gif" && data.Length >= 10)
        return (data[6] | data[7] << 8, data[8] | data[9] << 8);
    if (type == "image/jpeg")
    {
        var i = 2;
        while (i + 9 < data.Length)
        {
            if (data[i] != 0xff) { i++; continue; }
            var marker = data[i + 1];
            var length = data[i + 2] << 8 | data[i + 3];
            if (marker is 0xc0 or 0xc1 or 0xc2 or 0xc3 or 0xc5 or 0xc6 or 0xc7 or 0xc9 or 0xca or 0xcb or 0xcd or 0xce or 0xcf)
                return (data[i + 7] << 8 | data[i + 8], data[i + 5] << 8 | data[i + 6]);
            if (length < 2) break;
            i += length + 2;
        }
    }
    return (1200, 800);
}

static uint ReadBigEndianUInt32(byte[] bytes, int offset) =>
    (uint)(bytes[offset] << 24 | bytes[offset + 1] << 16 | bytes[offset + 2] << 8 | bytes[offset + 3]);

static void AppendMarkdownWithImages(StringBuilder output, string text, List<ChatImageGroup> groups, ZipArchive archive, StringBuilder relationships, ref int imageNumber, double imageScale)
{
    text = CleanChatMarkup(text);
    var tokenPattern = new Regex(@"\[\[CHATFOLIO_IMAGE_GROUP_(\d+)\]\]");
    var position = 0;
    foreach (Match token in tokenPattern.Matches(text))
    {
        AppendMarkdown(output, text[position..token.Index]);
        if (int.TryParse(token.Groups[1].Value, out var groupIndex) && groupIndex >= 0 && groupIndex < groups.Count)
        {
            foreach (var image in groups[groupIndex].Images ?? [])
            {
                if (!TryReadImage(image, out var bytes, out var extension, out _, out var width, out var height)) continue;
                imageNumber++;
                var relationshipId = $"rIdImage{imageNumber}";
                var mediaName = $"image{imageNumber}.{extension}";
                var mediaEntry = archive.CreateEntry($"word/media/{mediaName}", CompressionLevel.Optimal);
                using (var imageStream = mediaEntry.Open()) imageStream.Write(bytes);
                relationships.Append("<Relationship Id=\"").Append(relationshipId).Append("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"media/").Append(mediaName).Append("\"/>");
                AppendImage(output, relationshipId, mediaName, imageNumber, width, height, imageScale);
            }
        }
        position = token.Index + token.Length;
    }
    AppendMarkdown(output, text[position..]);
}

static void AppendPdfMarkdown(ColumnDescriptor column, string text, List<ChatImageGroup> groups, double imageScale)
{
    text = CleanChatMarkup(text);
    var tokenPattern = new Regex(@"\[\[CHATFOLIO_IMAGE_GROUP_(\d+)\]\]");
    var position = 0;
    foreach (Match token in tokenPattern.Matches(text))
    {
        AppendPdfText(column, text[position..token.Index]);
        if (int.TryParse(token.Groups[1].Value, out var groupIndex) && groupIndex >= 0 && groupIndex < groups.Count)
        {
            foreach (var image in groups[groupIndex].Images ?? [])
            {
                if (!TryReadImage(image, out var bytes, out _, out _, out var width, out var height)) continue;
                var scale = Math.Clamp(imageScale, 0.5, 1.5);
                var imageWidth = Math.Min(460, 342 * scale);
                var imageHeight = imageWidth * Math.Max(height, 1) / Math.Max(width, 1);
                if (imageHeight > 540) { imageWidth *= 540 / imageHeight; imageHeight = 540; }
                column.Item().PaddingTop(4).PaddingBottom(8).AlignCenter()
                    .Width((float)imageWidth).Height((float)imageHeight).Image(bytes).FitArea();
            }
        }
        position = token.Index + token.Length;
    }
    AppendPdfText(column, text[position..]);
}

static void AppendPdfText(ColumnDescriptor column, string markdown)
{
    var inCode = false;
    var lines = markdown.Replace("\r", "").Split('\n');
    for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
    {
        var line = lines[lineIndex].TrimEnd();
        if (line.TrimStart().StartsWith("```") || line.TrimStart().StartsWith("~~~")) { inCode = !inCode; continue; }
        if (string.IsNullOrWhiteSpace(line) || Regex.IsMatch(line.Trim(), "^([-*_])\\1\\1+$")) continue;

        if (!inCode && line.TrimStart().StartsWith('|') && lineIndex + 1 < lines.Length && IsTableSeparator(lines[lineIndex + 1]))
        {
            var rows = new List<List<string>> { ParseTableRow(line) };
            lineIndex += 2;
            while (lineIndex < lines.Length && lines[lineIndex].TrimStart().StartsWith('|'))
            {
                rows.Add(ParseTableRow(lines[lineIndex]));
                lineIndex++;
            }
            lineIndex--;
            AppendPdfTable(column, rows);
            continue;
        }

        var heading = Regex.Match(line, "^\\s{0,3}(#{1,6})\\s+(.+?)\\s*#*\\s*$");
        if (heading.Success)
        {
            var fontSize = Math.Max(11, 16 - heading.Groups[1].Value.Length);
            column.Item().PaddingTop(5).PaddingBottom(2).Text(text =>
            {
                text.DefaultTextStyle(style => style.FontSize(fontSize).Bold().FontColor("#315F48"));
                AddPdfInline(text, heading.Groups[2].Value);
            });
            continue;
        }

        var bullet = Regex.Match(line, "^\\s{0,3}[-*+]\\s+(.+)$");
        if (bullet.Success) line = "•  " + bullet.Groups[1].Value;
        var numbered = Regex.Match(line, "^\\s{0,3}(\\d+)[.)]\\s+(.+)$");
        if (numbered.Success) line = numbered.Groups[1].Value + ".  " + numbered.Groups[2].Value;
        var quote = Regex.Match(line, "^\\s{0,3}>\\s?(.*)$");
        if (quote.Success) line = "“" + quote.Groups[1].Value + "”";
        if (line.TrimStart().StartsWith('|')) line = "   " + line.Trim().Trim('|').Replace("|", "   │   ");

        var isCode = inCode;
        var content = line;
        column.Item().PaddingBottom(isCode ? 1 : 3).PaddingLeft(bullet.Success || numbered.Success || quote.Success ? 12 : 0)
            .Text(text => AddPdfInline(text, content, isCode));
    }
}

static void AppendPdfTable(ColumnDescriptor column, List<List<string>> rows)
{
    if (rows.Count == 0) return;
    var columnCount = Math.Max(1, rows.Max(row => row.Count));
    column.Item().PaddingTop(4).PaddingBottom(8).Table(table =>
    {
        table.ColumnsDefinition(definition =>
        {
            for (var index = 0; index < columnCount; index++) definition.RelativeColumn();
        });

        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var isHeader = rowIndex == 0;
            for (var cellIndex = 0; cellIndex < columnCount; cellIndex++)
            {
                var cellText = cellIndex < rows[rowIndex].Count ? StripMarkdown(rows[rowIndex][cellIndex]) : "";
                var cell = table.Cell()
                    .Border(0.5f)
                    .BorderColor("#D6DED5")
                    .Background(isHeader ? "#315F48" : rowIndex % 2 == 0 ? "#F3F6F2" : "#FFFFFF")
                    .Padding(5)
                    .Text(cellText)
                    .FontSize(9)
                    .FontColor(isHeader ? "#FFFFFF" : "#292D2A");
                if (isHeader) cell.Bold();
            }
        }
    });
}

static string StripMarkdown(string text)
{
    text = Regex.Replace(text, @"\[([^\]]+)\]\(https?://[^)]+\)", "$1");
    text = Regex.Replace(text, @"(\*\*|__|\*|_|`)", "");
    return text.Trim();
}

static void AddPdfInline(TextDescriptor descriptor, string text, bool code = false)
{
    var pattern = new Regex(@"(\*\*.+?\*\*|__.+?__|(?<!\*)\*[^*\n]+\*(?!\*)|(?<!_)_[^_\n]+_(?!_)|`[^`\n]+`|\[([^\]]+)\]\((https?://[^)]+)\))");
    var position = 0;
    foreach (Match match in pattern.Matches(text))
    {
        if (match.Index > position) AddPdfSpan(descriptor, text[position..match.Index], code: code);
        var token = match.Value;
        if (token.StartsWith("**") || token.StartsWith("__")) AddPdfSpan(descriptor, token[2..^2], bold: true, code: code);
        else if (token.StartsWith('`')) AddPdfSpan(descriptor, token[1..^1], code: true);
        else if (token.StartsWith('[')) AddPdfSpan(descriptor, match.Groups[2].Value + " (" + match.Groups[3].Value + ")", code: code);
        else AddPdfSpan(descriptor, token[1..^1], italic: true, code: code);
        position = match.Index + match.Length;
    }
    if (position < text.Length) AddPdfSpan(descriptor, text[position..], code: code);
}

static void AddPdfSpan(TextDescriptor descriptor, string text, bool bold = false, bool italic = false, bool code = false)
{
    var span = descriptor.Span(text);
    if (bold) span.Bold();
    if (italic) span.Italic();
    if (code) span.FontFamily("Lato").FontSize(9).FontColor("#52645A");
}

static string CleanChatMarkup(string text)
{
    text = Regex.Replace(text, "<\\s*Cite\\b[^>]*?/\\s*>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, "<\\s*Cite\\b[^>]*>.*?</\\s*Cite\\s*>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, "<\\s*badge\\b[^>]*>(.*?)</\\s*badge\\s*>", "$1", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, "<\\s*/?\\s*badge\\b[^>]*>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, "[ \\t]+\\n", "\n");
    return Regex.Replace(text, "\\n{3,}", "\n\n").Trim();
}

static void AppendMarkdown(StringBuilder output, string markdown)
{
    var lines = markdown.Replace("\r", "").Split('\n');
    var inCode = false;
    var code = new List<string>();

    for (var i = 0; i < lines.Length; i++)
    {
        var line = lines[i];
        if (line.TrimStart().StartsWith("```") || line.TrimStart().StartsWith("~~~"))
        {
            if (inCode)
            {
                foreach (var codeLine in code) AppendCodeParagraph(output, codeLine);
                code.Clear();
            }
            inCode = !inCode;
            continue;
        }
        if (inCode) { code.Add(line); continue; }
        if (string.IsNullOrWhiteSpace(line)) continue;

        if (line.TrimStart().StartsWith('|') && i + 1 < lines.Length && IsTableSeparator(lines[i + 1]))
        {
            var rows = new List<List<string>> { ParseTableRow(line) };
            i += 2;
            while (i < lines.Length && lines[i].TrimStart().StartsWith('|')) { rows.Add(ParseTableRow(lines[i])); i++; }
            i--;
            AppendTable(output, rows);
            continue;
        }

        var heading = Regex.Match(line, "^\\s{0,3}(#{1,6})\\s+(.+?)\\s*#*\\s*$");
        if (heading.Success)
        {
            var level = Math.Min(4, heading.Groups[1].Value.Length + 1);
            AppendParagraph(output, heading.Groups[2].Value, $"Heading{level}");
            continue;
        }
        var bullet = Regex.Match(line, "^\\s{0,3}[-*+]\\s+(.+)$");
        if (bullet.Success) { AppendParagraph(output, "• " + bullet.Groups[1].Value, null, 0, 360); continue; }
        var numbered = Regex.Match(line, "^\\s{0,3}(\\d+)[.)]\\s+(.+)$");
        if (numbered.Success) { AppendParagraph(output, numbered.Groups[1].Value + ". " + numbered.Groups[2].Value, null, 0, 360); continue; }
        var quote = Regex.Match(line, "^\\s{0,3}>\\s?(.*)$");
        if (quote.Success) { AppendParagraph(output, quote.Groups[1].Value, null, 0, 360, italic: true); continue; }
        if (Regex.IsMatch(line.Trim(), "^([-*_])\\1\\1+$")) continue;
        AppendParagraph(output, line);
    }

    if (inCode) foreach (var codeLine in code) AppendCodeParagraph(output, codeLine);
}

static bool IsTableSeparator(string line) => line.Trim().StartsWith('|') && Regex.IsMatch(line, "^[\\s|:\\-]+$") && line.Contains('-');
static List<string> ParseTableRow(string line)
{
    var cells = line.Trim().Trim('|').Split('|').Select(cell => cell.Trim()).ToList();
    return cells;
}

static void AppendTable(StringBuilder output, List<List<string>> rows)
{
    if (rows.Count == 0) return;
    var columns = Math.Max(1, rows.Max(row => row.Count));
    const int width = 9360;
    output.Append("<w:tbl><w:tblPr><w:tblW w:w=\"0\" w:type=\"auto\"/><w:tblBorders><w:top w:val=\"single\" w:sz=\"4\" w:color=\"D9E1D8\"/><w:left w:val=\"single\" w:sz=\"4\" w:color=\"D9E1D8\"/><w:bottom w:val=\"single\" w:sz=\"4\" w:color=\"D9E1D8\"/><w:right w:val=\"single\" w:sz=\"4\" w:color=\"D9E1D8\"/><w:insideH w:val=\"single\" w:sz=\"4\" w:color=\"D9E1D8\"/><w:insideV w:val=\"single\" w:sz=\"4\" w:color=\"D9E1D8\"/></w:tblBorders></w:tblPr><w:tblGrid>");
    for (var c = 0; c < columns; c++) output.Append("<w:gridCol w:w=\"").Append(width / columns).Append("\"/>");
    output.Append("</w:tblGrid>");

    for (var r = 0; r < rows.Count; r++)
    {
        if (rows[r].All(string.IsNullOrWhiteSpace) || rows[r].All(cell => Regex.IsMatch(cell, "^:?-{2,}:?$"))) continue;
        output.Append("<w:tr>");
        for (var c = 0; c < columns; c++)
        {
            var value = c < rows[r].Count ? rows[r][c] : "";
            output.Append("<w:tc><w:tcPr><w:tcW w:w=\"").Append(width / columns).Append("\" w:type=\"dxa\"/>");
            if (r == 0) output.Append("<w:shd w:fill=\"EEF3ED\"/>");
            output.Append("</w:tcPr><w:p><w:pPr><w:spacing w:after=\"80\"/></w:pPr>");
            AppendInline(output, value, bold: r == 0);
            output.Append("</w:p></w:tc>");
        }
        output.Append("</w:tr>");
    }
    output.Append("</w:tbl>");
}

static void AppendParagraph(StringBuilder output, string text, string? style = null, int spacingBefore = 0, int indent = 0, bool italic = false, bool pageBreakBefore = false)
{
    output.Append("<w:p><w:pPr>");
    if (!string.IsNullOrEmpty(style)) output.Append("<w:pStyle w:val=\"").Append(style).Append("\"/>");
    if (pageBreakBefore) output.Append("<w:pageBreakBefore/>");
    if (spacingBefore > 0) output.Append("<w:spacing w:before=\"").Append(spacingBefore).Append("\"/>");
    if (indent > 0) output.Append("<w:ind w:left=\"").Append(indent).Append("\"/>");
    output.Append("</w:pPr>");
    AppendInline(output, text, italic: italic);
    output.Append("</w:p>");
}

static void AppendInline(StringBuilder output, string text, bool bold = false, bool italic = false)
{
    var pattern = new Regex(@"(\*\*.+?\*\*|__.+?__|(?<!\*)\*[^*\n]+\*(?!\*)|(?<!_)_[^_\n]+_(?!_)|`[^`\n]+`|\[([^\]]+)\]\((https?://[^)]+)\))");
    var position = 0;
    foreach (Match match in pattern.Matches(text))
    {
        if (match.Index > position) AppendRun(output, text[position..match.Index], bold, italic);
        var token = match.Value;
        if (token.StartsWith("**") && token.EndsWith("**")) AppendRun(output, token[2..^2], true, italic);
        else if (token.StartsWith("__") && token.EndsWith("__")) AppendRun(output, token[2..^2], true, italic);
        else if (token.StartsWith('`')) AppendRun(output, token[1..^1], bold, italic, code: true);
        else if (token.StartsWith('[')) AppendRun(output, match.Groups[2].Value + " (" + match.Groups[3].Value + ")", bold, italic);
        else AppendRun(output, token[1..^1], bold, true);
        position = match.Index + match.Length;
    }
    if (position < text.Length) AppendRun(output, text[position..], bold, italic);
    if (text.Length == 0) AppendRun(output, "", bold, italic);
}

static void AppendRun(StringBuilder output, string text, bool bold = false, bool italic = false, bool code = false)
{
    output.Append("<w:r>");
    if (bold || italic || code)
    {
        output.Append("<w:rPr>");
        if (bold) output.Append("<w:b/>");
        if (italic) output.Append("<w:i/>");
        if (code) output.Append("<w:rFonts w:ascii=\"Consolas\" w:hAnsi=\"Consolas\"/><w:color w:val=\"52645A\"/>");
        output.Append("</w:rPr>");
    }
    output.Append("<w:t xml:space=\"preserve\">").Append(Xml(text)).Append("</w:t></w:r>");
}

static void AppendCodeParagraph(StringBuilder output, string text)
{
    output.Append("<w:p><w:pPr><w:spacing w:after=\"40\"/><w:ind w:left=\"240\"/><w:shd w:fill=\"F2F4F2\"/></w:pPr>");
    AppendRun(output, text, code: true);
    output.Append("</w:p>");
}

static void AppendImage(StringBuilder output, string relationshipId, string name, int number, int width, int height, double imageScale)
{
    const double baseWidth = 4_754_880;
    const double baseHeight = 5_029_200;
    const double pageWidth = 6_858_000;
    const double pageHeight = 8_686_800;
    var fit = Math.Min(baseWidth / Math.Max(width, 1), baseHeight / Math.Max(height, 1));
    var scale = Math.Min(fit * Math.Clamp(imageScale, 0.5, 1.5), Math.Min(pageWidth / Math.Max(width, 1), pageHeight / Math.Max(height, 1)));
    var cx = (long)(width * scale);
    var cy = (long)(height * scale);
    output.Append("<w:p><w:pPr><w:keepLines/><w:jc w:val=\"center\"/></w:pPr><w:r><w:drawing><wp:inline distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\"><wp:extent cx=\"").Append(cx).Append("\" cy=\"").Append(cy).Append("\"/><wp:docPr id=\"").Append(number).Append("\" name=\"").Append(name).Append("\"/><wp:cNvGraphicFramePr><a:graphicFrameLocks noChangeAspect=\"1\"/></wp:cNvGraphicFramePr><a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/picture\"><pic:pic><pic:nvPicPr><pic:cNvPr id=\"").Append(number).Append("\" name=\"").Append(name).Append("\"/><pic:cNvPicPr/></pic:nvPicPr><pic:blipFill><a:blip r:embed=\"").Append(relationshipId).Append("\"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill><pic:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"").Append(cx).Append("\" cy=\"").Append(cy).Append("\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>");
}

static bool TryReadImage(ChatImage image, out byte[] bytes, out string extension, out string contentType, out int width, out int height)
{
    bytes = []; extension = ""; contentType = ""; width = 1200; height = 800;
    if (image.Data.Length > 7_000_000) return false;
    try { bytes = Convert.FromBase64String(image.Data); } catch (FormatException) { return false; }
    contentType = image.ContentType;
    extension = contentType switch { "image/jpeg" => "jpg", "image/png" => "png", "image/gif" => "gif", _ => "" };
    if (extension.Length == 0 || bytes.Length == 0) return false;
    width = image.Width > 0 ? image.Width : width;
    height = image.Height > 0 ? image.Height : height;
    return true;
}

static string DocumentXml(string body) => "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\"><w:body>" + body + "<w:sectPr><w:pgSz w:w=\"12240\" w:h=\"15840\"/><w:pgMar w:top=\"1080\" w:right=\"720\" w:bottom=\"1080\" w:left=\"720\"/></w:sectPr></w:body></w:document>";

static string Xml(string value) => System.Security.SecurityElement.Escape(value) ?? "";
static string SafeFileName(string value) => Regex.Replace(string.IsNullOrWhiteSpace(value) ? "chatgpt-conversations" : value, "[^a-zA-Z0-9_-]", "-").Trim('-');
static void AddEntry(ZipArchive archive, string name, string content)
{
    var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
    using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
    writer.Write(content);
}

public record ImportRequest(string Url, bool IncludeInputText = true, bool IncludeImages = true);
public record ImportResult(bool Success, string Message, string Title, List<ImportMessage> Messages, int ImageCount);
public record MessageDraft(string Role, string Text, List<List<string>> ImageUrlGroups);
public record ImportMessage(string Role, string Text, List<ChatImageGroup> ImageGroups);
public record ChatImage(string Data, string ContentType, int Width, int Height, string Alt);
public record ChatImageGroup(List<ChatImage> Images);
public record DocumentMessage(string Role, string Text, List<ChatImageGroup> ImageGroups);
public record DocumentSection(string Title, List<DocumentMessage> Messages);
public record DocumentRequest(string FileName, int SpacingPoints, double ImageScale, bool PageBreakBetweenChats, List<DocumentSection> Sections);

[JsonSerializable(typeof(ImportRequest))]
[JsonSerializable(typeof(ImportResult))]
[JsonSerializable(typeof(List<ImportMessage>))]
[JsonSerializable(typeof(ImportMessage))]
[JsonSerializable(typeof(List<ChatImage>))]
[JsonSerializable(typeof(ChatImage))]
[JsonSerializable(typeof(List<ChatImageGroup>))]
[JsonSerializable(typeof(ChatImageGroup))]
[JsonSerializable(typeof(DocumentRequest))]
[JsonSerializable(typeof(List<DocumentSection>))]
[JsonSerializable(typeof(DocumentSection))]
[JsonSerializable(typeof(List<DocumentMessage>))]
[JsonSerializable(typeof(DocumentMessage))]
internal partial class AppJsonSerializerContext : JsonSerializerContext { }
