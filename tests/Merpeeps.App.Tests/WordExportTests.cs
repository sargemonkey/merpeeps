using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Merpeeps.Core;
using System.IO.Compression;
using Xunit;

namespace Merpeeps.App.Tests;

public class WordExportTests
{
    [AvaloniaTheory]
    [InlineData("flowchart LR\nA[Start] --> B[Finish]\n", true)]
    [InlineData("stateDiagram-v2\nA --> B\n", true)]
    [InlineData("classDiagram\nclass A\n", true)]
    [InlineData("erDiagram\nA\n", true)]
    [InlineData("pie\n\"One\":1\n", false)]
    public void WordExportAvailabilityMatchesNativeFamilyScopeWithoutChangingSource(string source, bool enabled)
    {
        var window = new MainWindow();
        window.Show(); window.LoadSourceForTest(source); Dispatcher.UIThread.RunJobs();
        try
        {
            var before = window.CurrentSource;
            Assert.Equal(enabled, window.FindControl<MenuItem>("MenuExportWord")!.IsEnabled);
            Assert.Equal(source, MerpeepsDoc.BodyOf(window.CurrentSource));
            Assert.Equal(before, window.CurrentSource);
            Assert.False(window.CanvasForTest.History!.CanUndo);
            if (enabled)
            {
                var output = window.WordForExport();
                using var zip = new ZipArchive(new MemoryStream(output.Document));
                Assert.NotNull(zip.GetEntry("word/document.xml"));
                Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith("word/media/", StringComparison.Ordinal));
                Assert.Equal(before, window.CurrentSource);
                Assert.False(window.CanvasForTest.History.CanUndo);
            }
        }
        finally { window.Close(); }
    }
}
