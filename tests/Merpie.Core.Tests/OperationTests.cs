using Merpie.Core;
using Merpie.Core.Editing;
using Merpie.Core.Model;
using Xunit;

namespace Merpie.Core.Tests;

/// <summary>
/// The operations layer is what an agent drives. It must go through the same
/// commands the editor uses, so agent edits are undoable and behave identically
/// to a human's — and must produce the same minimal diffs.
/// </summary>
public class OperationTests
{
    private const string Source = """
        flowchart TD
            api[API] --> db[(Database)]
            classDef external fill:#f96
        """;

    private static (DiagramModel Model, EditHistory History) Fresh()
    {
        var m = MerpieDocument.Load(Source);
        return (m, new EditHistory(m));
    }

    private static DiagramOperation Op(string op, params (string, object?)[] fields)
    {
        var d = new DiagramOperation { Op = op };
        foreach (var (k, v) in fields)
            d = k switch
            {
                "id" => d with { Id = (string?)v },
                "label" => d with { Label = (string?)v },
                "shape" => d with { Shape = (string?)v },
                "from" => d with { From = (string?)v },
                "to" => d with { To = (string?)v },
                "kind" => d with { Kind = (string?)v },
                "x" => d with { X = (double?)v },
                "y" => d with { Y = (double?)v },
                "ids" => d with { Ids = (string[]?)v },
                _ => d,
            };
        return d;
    }

    [Fact]
    public void BuildsADiagramFromABatch()
    {
        var (m, h) = Fresh();
        var result = OperationApplier.Apply(m, h, new[]
        {
            Op("addNode", ("id", "cache"), ("label", "Redis"), ("shape", "cylinder")),
            Op("addNode", ("id", "queue"), ("label", "Queue"), ("shape", "subroutine")),
            Op("connect", ("from", "api"), ("to", "cache"), ("label", "reads")),
            Op("connect", ("from", "api"), ("to", "queue"), ("kind", "dotted")),
        });

        Assert.True(result.Ok);
        Assert.Equal(4, result.Applied.Count);
        Assert.Equal(4, m.Nodes.Count);
        Assert.Equal(3, m.Edges.Count);
        Assert.Equal(NodeShape.Cylinder, m.Node("cache")!.Shape);
        // "dotted" means a dotted ARROW, which is what an agent asking for a
        // dotted link intends and what mermaid users write as `-.->`.
        Assert.Equal(EdgeKind.DottedArrow,
            m.Edges.First(e => e.To == "queue").Kind);
    }

    [Fact]
    public void DottedAndThickDefaultToArrowedVariants()
    {
        // Getting this wrong is silent: the diagram still renders, it just
        // means something different from what was asked for.
        Assert.Equal(EdgeKind.DottedArrow, OperationApplier.ParseKind("dotted"));
        Assert.Equal(EdgeKind.ThickArrow, OperationApplier.ParseKind("thick"));

        Assert.Equal(EdgeKind.Dotted, OperationApplier.ParseKind("dottedLine"));
        Assert.Equal(EdgeKind.Thick, OperationApplier.ParseKind("thickLine"));

        Assert.Equal(EdgeKind.Arrow, OperationApplier.ParseKind(null));
        Assert.Equal(EdgeKind.Open, OperationApplier.ParseKind("open"));
    }

    [Fact]
    public void AgentEditsAreUndoableLikeHumanEdits()
    {
        var (m, h) = Fresh();
        var before = m.Nodes.Count;

        OperationApplier.Apply(m, h, new[]
        {
            Op("addNode", ("id", "x1")),
            Op("connect", ("from", "api"), ("to", "x1")),
            Op("rename", ("id", "api"), ("label", "Gateway")),
        });

        while (h.CanUndo) h.Undo();

        Assert.Equal(before, m.Nodes.Count);
        Assert.Equal("API", m.Node("api")!.Label);
    }

    [Fact]
    public void FailedOperationsAreReportedAndDoNotClaimSuccess()
    {
        var (m, h) = Fresh();
        var result = OperationApplier.Apply(m, h, new[]
        {
            Op("addNode", ("id", "ok1")),
            Op("connect", ("from", "ok1"), ("to", "does-not-exist")),
            Op("rename", ("id", "nope"), ("label", "x")),
        });

        Assert.False(result.Ok);
        Assert.Single(result.Applied);
        Assert.Equal(2, result.Errors.Count);
        Assert.Contains(result.Errors, e => e.Contains("does-not-exist"));
    }

    [Fact]
    public void DuplicateNodeIdIsRejected()
    {
        var (m, h) = Fresh();
        var result = OperationApplier.Apply(m, h,
            new[] { Op("addNode", ("id", "api")) });

        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("already exists"));
    }

    [Fact]
    public void UnknownShapeAndKindAreRejectedClearly()
    {
        var (m, h) = Fresh();
        var shape = OperationApplier.Apply(m, h,
            new[] { Op("addNode", ("id", "z"), ("shape", "octagon")) });
        Assert.Contains(shape.Errors, e => e.Contains("unknown shape"));

        var kind = OperationApplier.Apply(m, h,
            new[] { Op("connect", ("from", "api"), ("to", "db"), ("kind", "squiggly")) });
        Assert.Contains(kind.Errors, e => e.Contains("unknown link kind"));
    }

    [Fact]
    public void AgentAddingOneNodeProducesAMinimalDiff()
    {
        // The whole point of the surgical writer for agents: adding a node must
        // not rewrite the document.
        var (m, h) = Fresh();
        OperationApplier.Apply(m, h, new[]
        {
            Op("addNode", ("id", "cache"), ("label", "Redis"), ("shape", "cylinder")),
            Op("connect", ("from", "api"), ("to", "cache")),
        });

        var saved = MerpieDocument.Save(Source, m);
        var before = MerpieDoc.BodyOf(Source).Replace("\r\n", "\n")
            .TrimEnd('\n').Split('\n');
        var after = MerpieDoc.BodyOf(saved).Replace("\r\n", "\n")
            .TrimEnd('\n').Split('\n');

        // Two lines added, none of the originals modified.
        Assert.Equal(before.Length + 2, after.Length);
        var cursor = 0;
        foreach (var line in before)
        {
            var found = Array.IndexOf(after, line, cursor);
            Assert.True(found >= 0, $"original line was modified: '{line}'");
            cursor = found + 1;
        }
        Assert.Contains("cache[(Redis)]", saved);
    }

    [Fact]
    public void DisconnectAndDeleteWork()
    {
        var (m, h) = Fresh();
        var r1 = OperationApplier.Apply(m, h,
            new[] { Op("disconnect", ("from", "api"), ("to", "db")) });
        Assert.True(r1.Ok);
        Assert.Empty(m.Edges);

        var r2 = OperationApplier.Apply(m, h,
            new[] { Op("delete", ("ids", new[] { "db" })) });
        Assert.True(r2.Ok);
        Assert.Null(m.Node("db"));
    }

    [Fact]
    public void MoveStoresPositionWithoutTouchingTheBody()
    {
        var (m, h) = Fresh();
        var r = OperationApplier.Apply(m, h,
            new[] { Op("move", ("id", "api"), ("x", 400.0), ("y", 250.0)) });

        Assert.True(r.Ok);
        Assert.Equal(400, m.Node("api")!.X);

        var saved = MerpieDocument.SavePositions(Source, m);
        Assert.Equal(MerpieDoc.BodyOf(Source), MerpieDoc.BodyOf(saved));
    }

    [Fact]
    public void DeclarativeOperationsEditUndoAndRoundTripAcrossAllThirtyThreeCatalogFamilies()
    {
        static DiagramOperation[] SampleOps(string familyId) => familyId switch
        {
            "flowchart" or "state" => [new() { Op = "addNode", Id = "Step1", Label = "First" }],
            "class" => [new() { Op = "addClass", Id = "Order" }, new() { Op = "addMember", Parent = "Order", Label = "int total" }],
            "er" => [new() { Op = "addEntity", Id = "CUSTOMER" }, new() { Op = "addAttribute", Parent = "CUSTOMER", Kind = "int", Id = "id" }],
            "sequence" => [new() { Op = "addParticipant", Id = "Client" }, new() { Op = "addParticipant", Id = "Api" }, new() { Op = "sendMessage", From = "Client", To = "Api", Label = "Ping" }],
            "pie" => [new() { Op = "addSlice", Label = "Core", Value = 40 }],
            "quadrant" => [new() { Op = "addPoint", Label = "Target", X = 0.7, Y = 0.8 }],
            "xy" => [new() { Op = "addSeries", Label = "Sales", Kind = "bar", Values = [4, 8, 12] }],
            "radar" => [new() { Op = "addAxis", Id = "A" }, new() { Op = "addAxis", Id = "B" }, new() { Op = "addAxis", Id = "C" }, new() { Op = "addCurve", Id = "Team", Values = [3, 4, 5] }],
            "mindmap" or "treeview" => [new() { Op = "addOutlineNode", Label = "Root" }],
            "timeline" => [new() { Op = "addPeriod", Label = "2026" }, new() { Op = "addEvent", Label = "Launch" }],
            "journey" => [new() { Op = "addSection", Label = "Onboarding" }, new() { Op = "addJourneyTask", Label = "Sign up", Value = 5 }],
            "packet" => [new() { Op = "addPacketField", Label = "Header", Value = 16 }],
            "kanban" => [new() { Op = "addColumn", Label = "Todo" }, new() { Op = "addCard", Label = "Ship", Parent = "Todo" }],
            "requirement" => [new() { Op = "addRequirement", Label = "AuditLog", Kind = "Requirement" }],
            "git" => [new() { Op = "addCommit", Id = "c1" }],
            "sankey" => [new() { Op = "addFlow", From = "Solar", To = "Grid", Value = 12 }],
            "treemap" => [new() { Op = "addTreemapNode", Label = "Compute", Value = 25 }],
            "block" => [new() { Op = "addBlock", Id = "A", Label = "Gateway" }],
            "architecture" => [new() { Op = "addArchitectureGroup", Id = "vpc", Label = "VPC" }, new() { Op = "addService", Id = "api", Label = "API", Parent = "vpc" }],
            "c4" => [new() { Op = "addC4Element", Id = "user", Label = "Customer", Kind = "Person" }],
            "gantt" => [new() { Op = "addGanttSection", Label = "Build" }, new() { Op = "addGanttTask", Id = "t1", Label = "Compile", Value = 2, Parent = "Build" }],
            "wardley" => [new() { Op = "addWardleyComponent", Label = "Platform", X = 0.65, Y = 0.75 }],
            "ishikawa" => [new() { Op = "setProblem", Label = "Latency" }, new() { Op = "addCause", Label = "Network" }],
            "cynefin" => [new() { Op = "addCynefinItem", Label = "Spike", Kind = "Complex" }],
            "venn" => [new() { Op = "addVennSet", Id = "A", Label = "Design", Value = 10 }],
            "railroad" => [new() { Op = "addGrammarRule", Id = "expr", Label = "term" }],
            "swimlane" => [new() { Op = "addLane", Id = "Ops", Label = "Operations" }, new() { Op = "addLaneStep", Id = "S1", Label = "Triage", Parent = "Ops" }],
            "usecase" => [new() { Op = "addActor", Id = "User", Label = "Customer" }, new() { Op = "addUseCase", Id = "Login", Label = "Sign in" }],
            "agentflow" => [new() { Op = "addAgentElement", Id = "plan", Label = "Planner" }],
            "eventmodeling" => [new() { Op = "addTimeframe", Label = "OrderPlaced", Kind = "Event" }],
            "zenuml" => [new() { Op = "addZenParticipant", Id = "Client" }, new() { Op = "addZenParticipant", Id = "Server" }, new() { Op = "addZenCall", From = "Client", To = "Server", Label = "fetch" }],
            _ => throw new ArgumentOutOfRangeException(nameof(familyId), familyId, null),
        };

        foreach (var family in MermaidDiagramCatalog.Families)
        {
            var draft = MermaidDiagramCatalog.CreateEmpty(family.Id);
            var history = new EditHistory(draft.Model);
            var beforeDescribe = DiagramStructure.DescribeJson(draft.Model);
            var ops = SampleOps(family.Id);

            var result = OperationApplier.Apply(draft.Model, history, ops);
            Assert.True(result.Ok, $"{family.Id} failed: {string.Join("; ", result.Errors)}");
            Assert.Equal(ops.Length, result.Applied.Count);

            var saved = MerpieDocument.Save(draft.Source, draft.Model);
            var reloaded = MerpieDocument.Load(saved);
            var afterDescribe = DiagramStructure.DescribeJson(reloaded);
            Assert.NotEqual(beforeDescribe, afterDescribe);

            while (history.CanUndo) history.Undo();
            Assert.Equal(beforeDescribe, DiagramStructure.DescribeJson(draft.Model));
        }
    }
}
