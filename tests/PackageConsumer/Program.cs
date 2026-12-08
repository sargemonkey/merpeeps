using System.Text.Json;
using System.Xml.Linq;
using Merpie.Core;
using Merpie.Core.Export;
using Merpie.Core.Model;
using Merpie.Render;
using Merpie.Scene;

var reports = new List<object>();
var families = MermaidDiagramCatalog.Families;
if (families.Count != 33 || families.Sum(f => f.Dialects.Count) != 48) throw new Exception("Catalog coverage changed.");
var context = new GanttEvaluationContext(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
foreach (var family in families)
foreach (var dialect in family.Dialects)
{
    var draft = MermaidDiagramCatalog.CreateEmpty(family.Id, dialect.Id);
    if (!draft.Capabilities.CanEdit || !draft.Capabilities.CanRenderNatively) throw new Exception("Missing typed family capability.");
    var empty = MerpieDocument.Load(MerpieDocument.Save(draft.Source, draft.Model));
    var source = Fixtures.Source(family.Id, dialect.Directive);
    var model = MerpieDocument.Load(source);
    var saved = MerpieDocument.Save(source, model);
    var reopened = MerpieDocument.Load(saved);
    if (empty.Kind != dialect.Directive || reopened.Kind != dialect.Directive) throw new Exception("Dialect drifted.");
    var svg = XDocument.Parse(SvgExporter.ToSvg(reopened, evaluationContext: context));
    if (svg.Root?.Name.LocalName != "svg" || !svg.Descendants().Any(e => e.Name.LocalName == "text" && !string.IsNullOrWhiteSpace(e.Value)))
        throw new Exception($"Vacuous populated output: {dialect.Id}");
    var transparent = XDocument.Parse(SvgExporter.ToSvg(reopened, evaluationContext: context, transparentBackground: true));
    if ((string?)transparent.Root?.Attribute("data-canvas-background") != "transparent" ||
        transparent.Root.Elements().Any(e => (string?)e.Attribute("data-canvas-background") == "true") ||
        !svg.Descendants().Where(e => e.Name.LocalName == "text").Select(e => e.Value)
            .SequenceEqual(transparent.Descendants().Where(e => e.Name.LocalName == "text").Select(e => e.Value)))
        throw new Exception($"Transparent output changed diagram content: {dialect.Id}");
    if (!WordExporter.Supports(reopened) || !PowerPointExporter.Supports(reopened))
        throw new Exception($"Native Office export support is missing: {dialect.Id}");
    var word = WordExporter.Export(reopened, evaluationContext: context);
    using (var wordArchive = new System.IO.Compression.ZipArchive(new MemoryStream(word.Document)))
    {
        var wordPart = wordArchive.GetEntry("word/document.xml") ?? throw new Exception("Packaged Word document is missing.");
        using var wordStream = wordPart.Open();
        if (!XDocument.Load(wordStream).Descendants().Any(e => e.Name.LocalName == "t" && !string.IsNullOrWhiteSpace(e.Value)) ||
            wordArchive.Entries.Any(e => e.FullName.StartsWith("word/media/", StringComparison.Ordinal)))
            throw new Exception($"Native editable Word output is missing: {dialect.Id}");
    }
    var presentation = PowerPointExporter.Export(reopened, evaluationContext: context);
    using (var archive = new System.IO.Compression.ZipArchive(new MemoryStream(presentation.Document)))
    {
        var slide = archive.GetEntry("ppt/slides/slide1.xml") ?? throw new Exception("Packaged PowerPoint slide is missing.");
        using var slideStream = slide.Open();
        if (!XDocument.Load(slideStream).Descendants().Any(e => e.Name.LocalName == "t" && !string.IsNullOrWhiteSpace(e.Value)) ||
            archive.Entries.Any(e => e.FullName.StartsWith("ppt/media/", StringComparison.Ordinal)))
            throw new Exception($"Native editable PowerPoint output is missing: {dialect.Id}");
    }
    var second = MerpieDocument.Save(saved, reopened);
    if (MerpieDoc.BodyOf(second) != MerpieDoc.BodyOf(saved)) throw new Exception($"Source body drift: {dialect.Id}");
    reports.Add(new { family = family.Id, dialect = dialect.Id, draft = true, populated = true,
        nativeSvg = true, transparentSvg = true, canGraphLayout = draft.Capabilities.CanLayout });
}
RenderAssets.Verify();
if (RenderAssets.MermaidVersion != "12.0.0" || !MermaidValidationPage.BuildShell().Contains("script"))
    throw new Exception("Packaged runtime/validation resources are missing.");
var scene = new SceneDocument { Scenes = [new() { Id = "slide", Elements = [new() {
    Id = "text", ContentRef = "body", Bounds = new(20, 30, 300, 80), Text = new() { FontSize = 24 } }] }] };
var sceneRoundTrip = SceneCodec.Read(SceneCodec.Write(scene));
if (!sceneRoundTrip.CanEdit || sceneRoundTrip.Document!.Scenes[0].Elements[0].ContentRef != "body")
    throw new Exception("Packed scene contract failed.");
var output = Environment.GetEnvironmentVariable("MERPIE_PACKAGE_REPORT");
if (!string.IsNullOrEmpty(output)) File.WriteAllText(output, JsonSerializer.Serialize(reports, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"PACKED NUGET CONSUMERS VERIFIED: {families.Count} families, {reports.Count} empty/populated dialects, Render assets and Scene round trip.");
