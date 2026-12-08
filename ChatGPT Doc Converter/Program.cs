using System.IO.Compression;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

const string ContentTypesXml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Default Extension=\"jpg\" ContentType=\"image/jpeg\"/><Default Extension=\"png\" ContentType=\"image/png\"/><Default Extension=\"gif\" ContentType=\"image/gif\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/><Override PartName=\"/word/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml\"/></Types>";
const string StylesXml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:styles xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii=\"Aptos\" w:hAnsi=\"Aptos\"/><w:sz w:val=\"22\"/></w:rPr></w:rPrDefault><w:pPrDefault><w:pPr><w:spacing w:after=\"120\" w:line=\"276\" w:lineRule=\"auto\"/></w:pPr></w:pPrDefault></w:docDefaults><w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/></w:style><w:style w:type=\"paragraph\" w:styleId=\"Heading1\"><w:name w:val=\"heading 1\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/><w:rPr><w:b/><w:color w:val=\"315F48\"/><w:sz w:val=\"34\"/></w:rPr></w:style><w:style w:type=\"paragraph\" w:styleId=\"Heading2\"><w:name w:val=\"heading 2\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/><w:rPr><w:b/><w:color w:val=\"315F48\"/><w:sz w:val=\"28\"/></w:rPr></w:style><w:style w:type=\"paragraph\" w:styleId=\"Heading3\"><w:name w:val=\"heading 3\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/><w:rPr><w:b/><w:sz w:val=\"24\"/></w:rPr></w:style><w:style w:type=\"paragraph\" w:styleId=\"Heading4\"><w:name w:val=\"heading 4\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/><w:rPr><w:b/><w:i/></w:rPr></w:style><w:style w:type=\"paragraph\" w:styleId=\"Speaker\"><w:name w:val=\"Speaker\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:rPr><w:b/><w:color w:val=\"71816F\"/><w:sz w:val=\"20\"/></w:rPr></w:style></w:styles>";

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 128 * 1024 * 1024);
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

app.MapPost("/api/upload-docx", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    const long maxFileBytes = 15 * 1024 * 1024;
    if (request.ContentLength is > maxFileBytes) return Results.BadRequest("Choose a .docx file smaller than 15 MB.");
    var uploadDirectory = Path.Combine(Path.GetTempPath(), "MukuPrintUploads");
    var uploadId = Guid.NewGuid().ToString("N");
    var path = Path.Combine(uploadDirectory, uploadId + ".docx");
    try
    {
        Directory.CreateDirectory(uploadDirectory);
        ExistingDocxStore.CleanExpired(uploadDirectory);
        app.Logger.LogInformation("Receiving continued Word document upload {UploadId} ({ContentLength} bytes).", uploadId, request.ContentLength);
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var buffer = new byte[64 * 1024];
            long total = 0;
            int read;
            while ((read = await request.Body.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += read;
                if (total > maxFileBytes) { output.Close(); File.Delete(path); return Results.BadRequest("Choose a .docx file smaller than 15 MB."); }
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            if (total == 0) { output.Close(); File.Delete(path); return Results.BadRequest("Choose a Word document first."); }
        }
        using (var file = File.OpenRead(path))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Read))
        {
            var document = zip.GetEntry("word/document.xml") ?? throw new InvalidDataException();
            using var xml = document.Open(); _ = XDocument.Load(xml);
        }
        ExistingDocxStore.Register(uploadId, path);
        app.Logger.LogInformation("Continued Word document upload {UploadId} validated successfully.", uploadId);
        return Results.Ok(new DocxUploadResult(uploadId));
    }
    catch (Exception ex) when (ex is InvalidDataException or IOException or XmlException or NotSupportedException)
    {
        TryDeleteUpload(path, app.Logger);
        app.Logger.LogWarning(ex, "Rejected continued Word document upload {UploadId}.", uploadId);
        return Results.BadRequest("This file could not be read as a standard .docx. Read-only or editing-restricted files work when they are not encrypted. Open encrypted files in Word, unlock them, and save a .docx copy first.");
    }
    catch (OperationCanceledException ex)
    {
        TryDeleteUpload(path, app.Logger);
        app.Logger.LogInformation(ex, "Continued Word document upload {UploadId} was canceled by the client.", uploadId);
        return Results.StatusCode(499);
    }
    catch (Exception ex)
    {
        TryDeleteUpload(path, app.Logger);
        app.Logger.LogError(ex, "Unexpected failure while receiving continued Word document upload {UploadId}.", uploadId);
        return Results.Text("The Word upload could not be completed. The app is still running; try again or share this error with support.", statusCode: StatusCodes.Status500InternalServerError);
    }
});

static void TryDeleteUpload(string path, ILogger logger)
{
    try { if (File.Exists(path)) File.Delete(path); }
    catch (Exception ex) { logger.LogWarning(ex, "Could not remove a partial Word upload at {UploadPath}.", path); }
}

app.MapPost("/api/docx", (DocumentRequest request) =>
{
    if (request.Sections.Count == 0) return Results.BadRequest("Add at least one conversation first.");
    var existingDocx = ExistingDocxStore.Read(request.ExistingDocxId);
    if (!string.IsNullOrWhiteSpace(request.ExistingDocxId) && existingDocx is null) return Results.BadRequest("The uploaded Word file expired. Upload it again and retry.");

    var stream = new MemoryStream();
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
            AppendParagraph(body, section.Title, "Heading1", pageBreakBefore: sectionIndex > 0 && request.PageBreakBetweenChats);

            foreach (var message in section.Messages)
            {
                AppendMessageSpacing(body, request.SpacingPoints);
                if (message.Role == "user")
                {
                    AppendUserBubble(body, message, archive, relationships, ref imageNumber, request.ImageScale);
                }
                else
                {
                    AppendParagraph(body, "ChatGPT", "Speaker", 100);
                    AppendMarkdownWithImages(body, message.Text ?? "", message.ImageGroups ?? [], archive, relationships, ref imageNumber, request.ImageScale);
                }
            }
        }

        relationships.Append("</Relationships>");
        AddEntry(archive, "word/_rels/document.xml.rels", relationships.ToString());
        AddEntry(archive, "word/styles.xml", StylesXml);
        AddEntry(archive, "word/document.xml", DocumentXml(body.ToString()));
    }

    if (existingDocx is not null)
    {
        try
        {
            var appended = AppendDocx(existingDocx, stream.ToArray());
            return Results.File(appended, "application/vnd.openxmlformats-officedocument.wordprocessingml.document", SafeFileName(request.FileName) + ".docx");
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or XmlException or ArgumentException or IOException or InvalidOperationException or NotSupportedException)
        {
            app.Logger.LogError(ex, "Failed to append the new conversations to the uploaded Word document.");
            return Results.BadRequest("Could not update this Word file. Please choose a valid .docx file and try again.");
        }
    }
    stream.Position = 0;
    return Results.File(stream, "application/vnd.openxmlformats-officedocument.wordprocessingml.document", SafeFileName(request.FileName) + ".docx");
});

app.MapPost("/api/pdf-from-docx", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    const long maxDocxBytes = 128 * 1024 * 1024;
    if (request.ContentLength is > maxDocxBytes) return Results.BadRequest("The Word document is too large to convert.");
    var converter = FindExecutable(Environment.GetEnvironmentVariable("SOFFICE_PATH") ?? "soffice");
    var workDirectory = Path.Combine(Path.GetTempPath(), "MukuPrintPdf", Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(workDirectory);
        var docxPath = Path.Combine(workDirectory, "document.docx");
        var pdfPath = Path.Combine(workDirectory, "document.pdf");
        await using (var output = new FileStream(docxPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            await request.Body.CopyToAsync(output, cancellationToken);
            if (output.Length == 0) return Results.BadRequest("No Word document was received for conversion.");
        }
        if (converter is null)
        {
            app.Logger.LogInformation("LibreOffice was not found; trying Microsoft Word for PDF export.");
            if (!OperatingSystem.IsWindows() || !await TryConvertWithMicrosoftWord(docxPath, pdfPath, workDirectory, cancellationToken))
                return Results.Text("PDF conversion needs LibreOffice or Microsoft Word on this computer. The Word document was created successfully.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        else
        {
            var start = new ProcessStartInfo
            {
                FileName = converter,
                WorkingDirectory = workDirectory,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("--headless");
            start.ArgumentList.Add("-env:UserInstallation=" + new Uri(Path.Combine(workDirectory, "profile")).AbsoluteUri);
            start.ArgumentList.Add("--convert-to");
            start.ArgumentList.Add("pdf:writer_pdf_Export");
            start.ArgumentList.Add("--outdir");
            start.ArgumentList.Add(workDirectory);
            start.ArgumentList.Add(docxPath);
            using var process = new Process { StartInfo = start };
            process.Start();
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw new TimeoutException("LibreOffice conversion exceeded 90 seconds.");
            }
            var stderr = await stderrTask;
            var stdout = await stdoutTask;
            if (process.ExitCode != 0 || !File.Exists(pdfPath))
            {
                app.Logger.LogError("LibreOffice DOCX-to-PDF conversion failed ({ExitCode}). stdout={Stdout} stderr={Stderr}", process.ExitCode, stdout, stderr);
                return Results.Text("PDF conversion failed. The Word document was created, but the PDF could not be generated.", statusCode: StatusCodes.Status500InternalServerError);
            }
        }
        var pdf = await File.ReadAllBytesAsync(pdfPath, cancellationToken);
        return Results.File(pdf, "application/pdf", "MukuPrint.pdf");
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        return Results.StatusCode(499);
    }
    catch (Exception ex) when (ex is IOException or InvalidOperationException)
    {
        app.Logger.LogError(ex, "DOCX-to-PDF conversion failed.");
        return Results.Text("PDF conversion failed. The Word document was created, but the PDF could not be generated.", statusCode: StatusCodes.Status500InternalServerError);
    }
    catch (TimeoutException ex)
    {
        app.Logger.LogError(ex, "DOCX-to-PDF conversion timed out.");
        return Results.Text("PDF conversion took too long. Your Word document was created successfully; try the PDF again.", statusCode: StatusCodes.Status504GatewayTimeout);
    }
    finally
    {
        try { if (Directory.Exists(workDirectory)) Directory.Delete(workDirectory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { app.Logger.LogWarning(ex, "Could not clean temporary PDF conversion files."); }
    }
});

static async Task<bool> TryConvertWithMicrosoftWord(string docxPath, string pdfPath, string workingDirectory, CancellationToken cancellationToken)
{
    var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
    if (!File.Exists(powershell)) return false;

    var script = "$ErrorActionPreference='Stop'; $word=$null; $doc=$null; try { $word=New-Object -ComObject Word.Application; $word.Visible=$false; $word.DisplayAlerts=0; $doc=$word.Documents.Open($args[0], $false, $true); $doc.ExportAsFixedFormat($args[1], 17); } finally { if ($doc) { $doc.Close(0) }; if ($word) { $word.Quit(0); [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($word) } }";
    var start = new ProcessStartInfo
    {
        FileName = powershell,
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardError = true,
        RedirectStandardOutput = true
    };
    start.ArgumentList.Add("-NoProfile");
    start.ArgumentList.Add("-NonInteractive");
    start.ArgumentList.Add("-ExecutionPolicy");
    start.ArgumentList.Add("Bypass");
    start.ArgumentList.Add("-Command");
    start.ArgumentList.Add(script);
    start.ArgumentList.Add(docxPath);
    start.ArgumentList.Add(pdfPath);

    using var process = new Process { StartInfo = start };
    process.Start();
    var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
    var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(90));
    try
    {
        await process.WaitForExitAsync(timeout.Token);
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        throw new TimeoutException("Microsoft Word conversion exceeded 90 seconds.");
    }

    var stderr = await stderrTask;
    var stdout = await stdoutTask;
    if (process.ExitCode == 0 && File.Exists(pdfPath)) return true;
    throw new InvalidOperationException($"Microsoft Word conversion failed ({process.ExitCode}). stdout={stdout} stderr={stderr}");
}

static string? FindExecutable(string executable)
{
    if (Path.IsPathRooted(executable)) return File.Exists(executable) ? executable : null;

    var extensions = OperatingSystem.IsWindows()
        ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';')
        : [""];
    var candidates = new List<string>();
    if (OperatingSystem.IsWindows())
    {
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LibreOffice", "program", "soffice.exe"));
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFilesX86)) candidates.Add(Path.Combine(programFilesX86, "LibreOffice", "program", "soffice.exe"));
    }

    foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
    {
        foreach (var extension in extensions)
        {
            var name = executable.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? executable : executable + extension;
            candidates.Add(Path.Combine(directory, name));
        }
    }

    return candidates.FirstOrDefault(File.Exists);
}

app.MapFallbackToFile("index.html");
app.Run();

static byte[] AppendDocx(byte[] originalBytes, byte[] additionBytes)
{
    XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    XNamespace rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    using var originalStream = new MemoryStream();
    originalStream.Write(originalBytes);
    originalStream.Position = 0;
    using var original = new ZipArchive(originalStream, ZipArchiveMode.Update, true);
    using var additionStream = new MemoryStream(additionBytes);
    using var addition = new ZipArchive(additionStream, ZipArchiveMode.Read, true);
    var originalDocEntry = original.GetEntry("word/document.xml") ?? throw new InvalidDataException();
    var additionDocEntry = addition.GetEntry("word/document.xml") ?? throw new InvalidDataException();
    XDocument originalDoc, additionDoc;
    using (var reader = originalDocEntry.Open()) originalDoc = XDocument.Load(reader);
    using (var reader = additionDocEntry.Open()) additionDoc = XDocument.Load(reader);
    var originalRelsEntry = original.GetEntry("word/_rels/document.xml.rels");
    var originalRels = originalRelsEntry is null ? new XDocument(new XElement(rel + "Relationships")) : LoadXml(originalRelsEntry);
    var additionRels = addition.GetEntry("word/_rels/document.xml.rels") is { } addRelsEntry ? LoadXml(addRelsEntry) : new XDocument(new XElement(rel + "Relationships"));
    var originalRelsRoot = originalRels.Root!;
    var maxRel = originalRelsRoot.Elements(rel + "Relationship").Select(x => Regex.Match((string?)x.Attribute("Id") ?? "", @"\d+$")).Where(m => m.Success).Select(m => int.Parse(m.Value)).DefaultIfEmpty(0).Max();
    var nextMedia = original.Entries.Select(x => Regex.Match(x.FullName, @"word/media/mukuprint-(\d+)\.")).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();
    foreach (var relation in additionRels.Root!.Elements(rel + "Relationship").Where(x => ((string?)x.Attribute("Target") ?? "").StartsWith("media/", StringComparison.OrdinalIgnoreCase)))
    {
        var oldId = (string?)relation.Attribute("Id") ?? "";
        var target = (string?)relation.Attribute("Target") ?? "";
        var sourcePath = "word/" + target;
        var sourceEntry = addition.GetEntry(sourcePath);
        if (sourceEntry is null) continue;
        var extension = Path.GetExtension(target);
        var newName = $"mukuprint-{++nextMedia}{extension}";
        var newId = $"rIdMuku{++maxRel}";
        foreach (var attr in additionDoc.Descendants().Attributes(r + "embed").Where(a => a.Value == oldId)) attr.Value = newId;
        relation.SetAttributeValue("Id", newId);
        relation.SetAttributeValue("Target", "media/" + newName);
        // The appended document body now points at this new relationship ID, so
        // register that relationship in the destination package as well.
        originalRelsRoot.Add(new XElement(relation));
        using var from = sourceEntry.Open(); using var to = original.CreateEntry("word/media/" + newName).Open(); from.CopyTo(to);
    }
    var originalBody = originalDoc.Root?.Element(w + "body") ?? throw new InvalidDataException();
    var additionBody = additionDoc.Root?.Element(w + "body") ?? throw new InvalidDataException();
    var sectPr = originalBody.Element(w + "sectPr"); sectPr?.Remove();
    foreach (var node in additionBody.Elements().Where(e => e.Name != w + "sectPr")) originalBody.Add(new XElement(node));
    if (sectPr is not null) originalBody.Add(sectPr);
    // Editing restrictions in settings can make the appended copy open read-only; remove those flags from the output copy.
    if (original.GetEntry("word/settings.xml") is { } settingsEntry)
    {
        var settings = LoadXml(settingsEntry);
        settings.Root?.Elements(w + "documentProtection").Remove();
        settings.Root?.Elements(w + "writeProtection").Remove();
        settingsEntry.Delete();
        AddEntry(original, "word/settings.xml", settings.ToString(SaveOptions.DisableFormatting));
    }
    originalDocEntry.Delete(); AddEntry(original, "word/document.xml", originalDoc.ToString(SaveOptions.DisableFormatting));
    originalRelsEntry?.Delete(); AddEntry(original, "word/_rels/document.xml.rels", originalRels.ToString(SaveOptions.DisableFormatting));
    original.Dispose();
    return originalStream.ToArray();
}

static XDocument LoadXml(ZipArchiveEntry entry) { using var stream = entry.Open(); return XDocument.Load(stream); }

static void AppendMessageSpacing(StringBuilder output, int spacingPoints)
{
    var spacing = Math.Clamp(spacingPoints, 0, 72) * 20;
    if (spacing > 0)
        output.Append("<w:p><w:pPr><w:spacing w:after=\"").Append(spacing).Append("\" w:line=\"20\" w:lineRule=\"exact\"/></w:pPr><w:r><w:rPr><w:sz w:val=\"2\"/></w:rPr><w:t xml:space=\"preserve\"> </w:t></w:r></w:p>");
}

static void AppendUserBubble(StringBuilder output, DocumentMessage message, ZipArchive archive, StringBuilder relationships, ref int imageNumber, double imageScale)
{
    var bubbleContent = new StringBuilder();
    bubbleContent.Append("<w:p><w:pPr><w:jc w:val=\"right\"/><w:spacing w:after=\"60\"/></w:pPr><w:r><w:rPr><w:b/><w:color w:val=\"315F86\"/></w:rPr><w:t>You</w:t></w:r></w:p>");
    AppendMarkdownWithImages(bubbleContent, message.Text ?? "", message.ImageGroups ?? [], archive, relationships, ref imageNumber, imageScale, bold: true, rightAlign: true);
    output.Append("<w:p><w:pPr><w:jc w:val=\"right\"/></w:pPr><w:r><w:pict><v:roundrect id=\"MukuBubble").Append(Guid.NewGuid().ToString("N"))
        .Append("\" arcsize=\"14%\" fillcolor=\"#E8F1FF\" strokecolor=\"#D9E8FC\" strokeweight=\"0.75pt\" style=\"width:5.4in;mso-fit-shape-to-text:t\"><v:textbox inset=\"0.14in,0.10in,0.14in,0.10in\"><w:txbxContent>")
        .Append(bubbleContent)
        .Append("</w:txbxContent></v:textbox></v:roundrect></w:pict></w:r></w:p>");
}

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
    messageText = Regex.Replace(messageText, @"<\s*AsyncImage(?:Group)?\b[^>]*?/?>|\uE200image_group\uE202[\s\S]*?\uE201", _ => $"[[CHATFOLIO_IMAGE_GROUP_{markerIndex++}]]", RegexOptions.IgnoreCase | RegexOptions.Singleline);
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

static void AppendMarkdownWithImages(StringBuilder output, string text, List<ChatImageGroup> groups, ZipArchive archive, StringBuilder relationships, ref int imageNumber, double imageScale, bool bold = false, bool rightAlign = false)
{
    text = CleanChatMarkup(text);
    var position = 0;
    foreach (Match token in WordRegex.ImageGroupToken.Matches(text))
    {
        AppendMarkdown(output, text[position..token.Index], bold, rightAlign);
        if (int.TryParse(token.Groups[1].Value, out var groupIndex) && groupIndex >= 0 && groupIndex < groups.Count)
        {
            foreach (var image in groups[groupIndex].Images ?? [])
            {
                if (!TryReadImage(image, out var bytes, out var extension, out _, out var width, out var height)) continue;
                imageNumber++;
                var relationshipId = $"rIdImage{imageNumber}";
                var mediaName = $"image{imageNumber}.{extension}";
                // Image formats are already compressed; avoid spending CPU recompressing them.
                var mediaEntry = archive.CreateEntry($"word/media/{mediaName}", CompressionLevel.NoCompression);
                using (var imageStream = mediaEntry.Open()) imageStream.Write(bytes);
                relationships.Append("<Relationship Id=\"").Append(relationshipId).Append("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"media/").Append(mediaName).Append("\"/>");
                AppendImage(output, relationshipId, mediaName, imageNumber, width, height, imageScale);
            }
        }
        position = token.Index + token.Length;
    }
    AppendMarkdown(output, text[position..], bold, rightAlign);
}

static string CleanChatMarkup(string text)
{
    text = Regex.Replace(text, "<\\s*Cite\\b[^>]*?/\\s*>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, "<\\s*Cite\\b[^>]*>.*?</\\s*Cite\\s*>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, "<\\s*badge\\b[^>]*>(.*?)</\\s*badge\\s*>", "$1", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, "<\\s*/?\\s*badge\\b[^>]*>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, "<\\s*Entity\\b([^>]*)/?>", match =>
    {
        var attributes = match.Groups[1].Value;
        var value = Regex.Match(attributes, "\\bvalue\\s*=\\s*['\"]([^'\"]*)['\"]", RegexOptions.IgnoreCase).Groups[1].Value;
        var location = Regex.Match(attributes, "\\blocation\\s*=\\s*['\"]([^'\"]*)['\"]", RegexOptions.IgnoreCase).Groups[1].Value;
        value = WebUtility.HtmlDecode(value);
        location = WebUtility.HtmlDecode(location);
        return string.IsNullOrWhiteSpace(value) ? "" : string.IsNullOrWhiteSpace(location) ? value : $"{value} ({location})";
    }, RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, @"\uE200(?<kind>cite|entity|image_group)\uE202(?<payload>.*?)\uE201", match =>
    {
        if (match.Groups["kind"].Value.Equals("entity", StringComparison.OrdinalIgnoreCase))
            return FormatStructuredEntity(match.Groups["payload"].Value);
        // These tokens are metadata. Image-group tokens were already replaced with image placeholders.
        return "";
    }, RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, "<\\s*/?\\s*(?:box|row)\\b[^>]*>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, "(?m)^[ \\t]+$", "");
    text = Regex.Replace(text, "[ \\t]+\\n", "\n");
    return Regex.Replace(text, "\\n{3,}", "\n\n").Trim();
}

static string FormatStructuredEntity(string payload)
{
    try
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return "";
        var values = document.RootElement.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => WebUtility.HtmlDecode(item.GetString() ?? "").Trim())
            .Where(value => value.Length > 0)
            .ToArray();
        var name = values.Length >= 2 ? values[1] : values.FirstOrDefault() ?? "";
        var location = values.Length >= 3 ? values[2] : "";
        return name.Length == 0 ? "" : location.Length == 0 ? name : $"{name} ({location})";
    }
    catch (JsonException) { return ""; }
}

static void AppendMarkdown(StringBuilder output, string markdown, bool bold = false, bool rightAlign = false)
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
                foreach (var codeLine in code) AppendCodeParagraph(output, codeLine, bold, rightAlign);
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
            AppendTable(output, rows, bold, rightAlign);
            continue;
        }

        var heading = Regex.Match(line, "^\\s{0,3}(#{1,6})\\s+(.+?)\\s*#*\\s*$");
        if (heading.Success)
        {
            var level = Math.Min(4, heading.Groups[1].Value.Length + 1);
            AppendParagraph(output, heading.Groups[2].Value, $"Heading{level}", bold: bold, rightAlign: rightAlign);
            continue;
        }
        var bullet = Regex.Match(line, "^\\s{0,3}[-*+]\\s+(.+)$");
        if (bullet.Success) { AppendParagraph(output, "• " + bullet.Groups[1].Value, null, 0, 360, bold: bold, rightAlign: rightAlign); continue; }
        var numbered = Regex.Match(line, "^\\s{0,3}(\\d+)[.)]\\s+(.+)$");
        if (numbered.Success) { AppendParagraph(output, numbered.Groups[1].Value + ". " + numbered.Groups[2].Value, null, 0, 360, bold: bold, rightAlign: rightAlign); continue; }
        var quote = Regex.Match(line, "^\\s{0,3}>\\s?(.*)$");
        if (quote.Success) { AppendParagraph(output, quote.Groups[1].Value, null, 0, 360, italic: true, bold: bold, rightAlign: rightAlign); continue; }
        if (Regex.IsMatch(line.Trim(), "^([-*_])\\1\\1+$")) continue;
        AppendParagraph(output, line, bold: bold, rightAlign: rightAlign);
    }

    if (inCode) foreach (var codeLine in code) AppendCodeParagraph(output, codeLine, bold, rightAlign);
}

static bool IsTableSeparator(string line) => line.Trim().StartsWith('|') && Regex.IsMatch(line, "^[\\s|:\\-]+$") && line.Contains('-');
static List<string> ParseTableRow(string line)
{
    var cells = line.Trim().Trim('|').Split('|').Select(cell => cell.Trim()).ToList();
    return cells;
}

static void AppendTable(StringBuilder output, List<List<string>> rows, bool allBold = false, bool rightAlign = false)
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
            output.Append("</w:tcPr><w:p><w:pPr><w:spacing w:after=\"80\"/>");
            if (rightAlign) output.Append("<w:jc w:val=\"right\"/>");
            output.Append("</w:pPr>");
            AppendInline(output, value, bold: r == 0 || allBold);
            output.Append("</w:p></w:tc>");
        }
        output.Append("</w:tr>");
    }
    output.Append("</w:tbl>");
}

static void AppendParagraph(StringBuilder output, string text, string? style = null, int spacingBefore = 0, int indent = 0, bool italic = false, bool pageBreakBefore = false, bool bold = false, bool rightAlign = false)
{
    output.Append("<w:p><w:pPr>");
    if (!string.IsNullOrEmpty(style)) output.Append("<w:pStyle w:val=\"").Append(style).Append("\"/>");
    if (pageBreakBefore) output.Append("<w:pageBreakBefore/>");
    if (spacingBefore > 0) output.Append("<w:spacing w:before=\"").Append(spacingBefore).Append("\"/>");
    if (indent > 0) output.Append("<w:ind w:left=\"").Append(indent).Append("\"/>");
    if (rightAlign) output.Append("<w:jc w:val=\"right\"/>");
    output.Append("</w:pPr>");
    AppendInline(output, text, bold: bold, italic: italic);
    output.Append("</w:p>");
}

static void AppendInline(StringBuilder output, string text, bool bold = false, bool italic = false)
{
    var position = 0;
    foreach (Match match in WordRegex.InlineMarkdown.Matches(text))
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

static void AppendCodeParagraph(StringBuilder output, string text, bool bold = false, bool rightAlign = false)
{
    output.Append("<w:p><w:pPr><w:spacing w:after=\"40\"/><w:ind w:left=\"240\"/><w:shd w:fill=\"F2F4F2\"/>");
    if (rightAlign) output.Append("<w:jc w:val=\"right\"/>");
    output.Append("</w:pPr>");
    AppendRun(output, text, bold: bold, code: true);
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

static string DocumentXml(string body) => "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\" xmlns:v=\"urn:schemas-microsoft-com:vml\"><w:body>" + body + "<w:sectPr><w:pgSz w:w=\"12240\" w:h=\"15840\"/><w:pgMar w:top=\"1080\" w:right=\"720\" w:bottom=\"1080\" w:left=\"720\"/></w:sectPr></w:body></w:document>";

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
public record DocxUploadResult(string Id);
public record DocumentRequest(string FileName, int SpacingPoints, double ImageScale, bool PageBreakBetweenChats, List<DocumentSection> Sections, string? ExistingDocxId = null);

static class ExistingDocxStore
{
    private static readonly ConcurrentDictionary<string, (string Path, DateTime UploadedAt)> Files = new(StringComparer.Ordinal);
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    public static void Register(string id, string path) => Files[id] = (path, DateTime.UtcNow);

    public static byte[]? Read(string? id)
    {
        if (id is null || !Files.TryGetValue(id, out var file) || !File.Exists(file.Path)) return null;
        return File.ReadAllBytes(file.Path);
    }

    public static void CleanExpired(string directory)
    {
        var cutoff = DateTime.UtcNow - Lifetime;
        foreach (var file in Files)
        {
            if (file.Value.UploadedAt >= cutoff || !Files.TryRemove(file.Key, out var removed)) continue;
            try { File.Delete(removed.Path); } catch (IOException) { }
        }
        foreach (var path in Directory.EnumerateFiles(directory, "*.docx"))
        {
            try { if (File.GetLastWriteTimeUtc(path) < cutoff) File.Delete(path); } catch (IOException) { }
        }
    }
}

static class WordRegex
{
    public static readonly Regex ImageGroupToken = new(@"\[\[CHATFOLIO_IMAGE_GROUP_(\d+)\]\]");
    public static readonly Regex InlineMarkdown = new(@"(\*\*.+?\*\*|__.+?__|(?<!\*)\*[^*\n]+\*(?!\*)|(?<!_)_[^_\n]+_(?!_)|`[^`\n]+`|\[([^\]]+)\]\((https?://[^)]+)\))");
}

[JsonSerializable(typeof(ImportRequest))]
[JsonSerializable(typeof(ImportResult))]
[JsonSerializable(typeof(List<ImportMessage>))]
[JsonSerializable(typeof(ImportMessage))]
[JsonSerializable(typeof(List<ChatImage>))]
[JsonSerializable(typeof(ChatImage))]
[JsonSerializable(typeof(List<ChatImageGroup>))]
[JsonSerializable(typeof(ChatImageGroup))]
[JsonSerializable(typeof(DocumentRequest))]
[JsonSerializable(typeof(DocxUploadResult))]
[JsonSerializable(typeof(List<DocumentSection>))]
[JsonSerializable(typeof(DocumentSection))]
[JsonSerializable(typeof(List<DocumentMessage>))]
[JsonSerializable(typeof(DocumentMessage))]
internal partial class AppJsonSerializerContext : JsonSerializerContext { }
