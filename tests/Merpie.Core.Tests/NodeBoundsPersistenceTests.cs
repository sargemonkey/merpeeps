using Merpie.Core.Editing;
using Merpie.Core.Model;
using Xunit;

namespace Merpie.Core.Tests;

public class NodeBoundsPersistenceTests
{
    private const string Label = "Review the proposed design and approve changes";
    private const string Source = "flowchart TD\n A[Review the proposed design and approve changes]\n";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultSizedBoundsInFreshSourceStayDefault(bool wasExplicit)
    {
        var model = MerpieDocument.Load(Source);
        var node = Assert.Single(model.Nodes);
        node.Width = 160;
        node.Height = 56;
        node.HasExplicitPosition = wasExplicit;

        var saved = MerpieDocument.SavePositions(Source, model);
        var reopened = Assert.Single(MerpieDocument.Load(saved).Nodes);

        Assert.Equal(160, reopened.Width);
        Assert.Equal(56, reopened.Height);
        Assert.Equal(Label, reopened.Label);
        Assert.Equal(Source, MerpieDoc.BodyOf(saved));
        Assert.Equal(wasExplicit, node.HasExplicitPosition);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UndoToDefaultBoundsSurvivesSavingOverALargerSize(bool wasExplicit)
    {
        var draft = MermaidDiagramCatalog.CreateEmpty("flowchart");
        var node = new DiagramNode
        {
            Id = "A", Label = Label, TextColor = "#FF0000",
            Fill = "#FFFFFF", Stroke = "#123456", Icon = "database",
            HasExplicitPosition = wasExplicit,
        };
        new AddNodeCommand(node).Do(draft.Model);
        node.Width = 600;
        node.Height = 120;
        node.HasExplicitPosition = true;
        var enlarged = MerpieDocument.Save(draft.Source, draft.Model);
        var enlargedNode = Assert.Single(MerpieDocument.Load(enlarged).Nodes);
        Assert.Equal(600, enlargedNode.Width);
        Assert.Equal(120, enlargedNode.Height);

        node.Width = 160;
        node.Height = 56;
        node.HasExplicitPosition = wasExplicit;
        var restored = MerpieDocument.SavePositions(enlarged, draft.Model);
        Assert.Equal(160, node.Width);
        Assert.Equal(56, node.Height);
        var reopened = Assert.Single(MerpieDocument.Load(restored).Nodes);

        Assert.Equal(160, reopened.Width);
        Assert.Equal(56, reopened.Height);
        Assert.Equal(Label, reopened.Label);
        Assert.Equal(node.Fill, reopened.Fill);
        Assert.Equal(node.Stroke, reopened.Stroke);
        Assert.Equal(node.TextColor, reopened.TextColor);
        Assert.Equal(node.Icon, reopened.Icon);
        Assert.Equal(MerpieDoc.BodyOf(enlarged), MerpieDoc.BodyOf(restored));
    }

    [Fact]
    public void OrdinarySaveAlsoRetainsDefaultBoundsWhenGeometryIsExplicit()
    {
        var model = MerpieDocument.Load(Source);
        var node = Assert.Single(model.Nodes);
        node.Width = 600;
        node.Height = 120;
        node.HasExplicitPosition = true;
        var enlarged = MerpieDocument.Save(Source, model);

        node.Width = 160;
        node.Height = 56;
        var saved = MerpieDocument.Save(enlarged, model);
        var reopened = Assert.Single(MerpieDocument.Load(saved).Nodes);
        Assert.Equal(160, reopened.Width);
        Assert.Equal(56, reopened.Height);
        Assert.Equal(Source, MerpieDoc.BodyOf(saved));
    }

    [Theory]
    [InlineData(600, 56)]
    [InlineData(160, 120)]
    public void DefaultDimensionsOverwriteOldMetadataIndependently(double width, double height)
    {
        var model = MerpieDocument.Load(Source);
        var node = Assert.Single(model.Nodes);
        node.Width = width;
        node.Height = height;
        var enlarged = MerpieDocument.SavePositions(Source, model);
        node.Width = 160;
        node.Height = 56;
        var saved = MerpieDocument.SavePositions(enlarged, model);
        var metadata = System.Text.Json.Nodes.JsonNode.Parse(
            MerpieDoc.ToJson(MerpieDoc.Parse(saved)));
        var bounds = metadata!["layout"]!["nodes"]!["A"]!;

        Assert.NotNull(bounds["w"]);
        Assert.NotNull(bounds["h"]);
        Assert.Equal(160, bounds["w"]!.GetValue<double>());
        Assert.Equal(56, bounds["h"]!.GetValue<double>());
        var reopened = Assert.Single(MerpieDocument.Load(saved).Nodes);
        Assert.Equal(160, reopened.Width);
        Assert.Equal(56, reopened.Height);
    }

    [Fact]
    public void OrdinarySaveDoesNotPinUnpositionedGeometry()
    {
        var model = MerpieDocument.Load(Source);
        var saved = MerpieDocument.Save(Source, model);
        Assert.DoesNotContain("layout:", saved);
        Assert.False(model.AnyExplicitPositions);
    }

    [Theory]
    [InlineData("flowchart LR\nA[One]\n")]
    [InlineData("stateDiagram-v2\nA\n")]
    [InlineData("classDiagram\nclass A\n")]
    [InlineData("erDiagram\nA\n")]
    public void SavingAfterMoveUndoClearsAlreadySavedPinCoordinates(string source)
    {
        var model = MerpieDocument.Load(source);
        var node = model.Nodes.Single();
        var before = (node.X, node.Y);
        var history = new EditHistory(model);
        history.Apply(new MoveNodesCommand([(node, node.X, node.Y, node.X + 100, node.Y + 50)]));
        var saved = MerpieDocument.Save(source, model);
        history.Undo();
        var reopened = MerpieDocument.Load(MerpieDocument.Save(saved, model)).Nodes.Single();
        Assert.False(reopened.HasExplicitPosition);
        Assert.Equal(before, (reopened.X, reopened.Y));
    }
}
