using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace Merpie.App.Tests;

public class PowerPointExportTests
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
    public void PowerPointExportCreatesNativeObjectsAcrossAllSupportedFamiliesWithoutEditingSource(string source)
    {
        var window = new MainWindow();
        window.Show(); window.LoadSourceForTest(source); Dispatcher.UIThread.RunJobs();
        try
        {
            var before = window.CurrentSource;
            Assert.True(window.FindControl<MenuItem>("MenuExportPowerPoint")?.IsEnabled);
            var result = window.PowerPointForExport();
            using var zip = new ZipArchive(new MemoryStream(result.Document));
            Assert.NotNull(zip.GetEntry("ppt/slides/slide1.xml"));
            Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith("ppt/media/", StringComparison.Ordinal));
            Assert.Equal(before, window.CurrentSource);
            Assert.False(window.CanvasForTest.History!.CanUndo);
        }
        finally { window.Close(); }
    }
}
