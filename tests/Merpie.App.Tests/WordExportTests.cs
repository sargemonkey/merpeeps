using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Merpie.Core;
using System.IO.Compression;
using Xunit;

namespace Merpie.App.Tests;

public class WordExportTests
{
    [AvaloniaTheory]
    [InlineData("flowchart LR\nA[Start] --> B[Finish]\n")]
    [InlineData("stateDiagram-v2\nA --> B\n")]
    [InlineData("classDiagram\nclass A\n")]
    [InlineData("erDiagram\nA\n")]
    [InlineData("pie\n\"One\":1\n")]
    [InlineData("sequenceDiagram\nA->>B: Hi\n")]
    [InlineData("gantt\nsection Build\nTask :a,2026-01-05,2d\n")]
    [InlineData("C4Context\nPerson(u,\"User\")\n")]
    [InlineData("zenuml\nClient->Service.load()\n")]
    public void WordExportIsEnabledAcrossAllSupportedFamiliesWithoutChangingSource(string source)
    {
        var window = new MainWindow();
        window.Show(); window.LoadSourceForTest(source); Dispatcher.UIThread.RunJobs();
        try
        {
            var before = window.CurrentSource;
            Assert.True(window.FindControl<MenuItem>("MenuExport")!.IsEnabled);
            Assert.True(window.FindControl<MenuItem>("MenuExportSvg")!.IsEnabled);
            Assert.True(window.FindControl<MenuItem>("MenuExportWord")!.IsEnabled);
            Assert.Equal(source, MerpieDoc.BodyOf(window.CurrentSource));
            Assert.Equal(before, window.CurrentSource);
            Assert.False(window.CanvasForTest.History!.CanUndo);
            var output = window.WordForExport();
            using var zip = new ZipArchive(new MemoryStream(output.Document));
            Assert.NotNull(zip.GetEntry("word/document.xml"));
            Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith("word/media/", StringComparison.Ordinal));
            Assert.Equal(before, window.CurrentSource);
            Assert.False(window.CanvasForTest.History.CanUndo);
        }
        finally { window.Close(); }
    }
}
