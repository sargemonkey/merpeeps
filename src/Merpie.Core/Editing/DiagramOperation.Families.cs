using System.Globalization;
using System.Text.Json.Nodes;
using Merpie.Core.Model;

namespace Merpie.Core.Editing;

public static partial class OperationApplier
{
    private static string NewItemId() => "op" + Guid.NewGuid().ToString("N");

    private static string Required(string? value, string field, string op) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException($"{op} requires '{field}'");

    private static string? TryApplyFamilyOperation(DiagramModel model, EditHistory history, DiagramOperation op)
    {
        var verb = op.Op.ToLowerInvariant();
        if (model.ClassOptions is not null)
        {
            return verb switch
            {
                "addclass" => Apply(history, new AddClassElementCommand(
                    ClassEditing.CreateClass(Required(op.Id, "id", op.Op), op.Label)), $"added class '{op.Id}'"),
                "addmember" => Apply(history, ClassEditing.AddMember(
                    model.Node(Required(op.Parent, "parent", op.Op)) ?? throw new InvalidOperationException($"unknown class '{op.Parent}'"),
                    new ClassMember(op.Id ?? NewItemId(),
                        Required(op.Label, "label", op.Op).Contains('(') ? ClassMemberKind.Operation : ClassMemberKind.Attribute,
                        op.Label!)), $"added member to '{op.Parent}'"),
                "connectclasses" => Apply(history, new AddClassRelationshipCommand(new DiagramEdge
                {
                    From = Required(op.From, "from", op.Op), To = Required(op.To, "to", op.Op), Label = op.Label,
                    ClassRelationship = new ClassRelationship(),
                }), $"connected class '{op.From}' to '{op.To}'"),
                _ => null,
            };
        }

        if (model.EntityOptions is not null)
        {
            return verb switch
            {
                "addentity" => Apply(history, new AddEntityCommand(
                    EntityEditing.CreateEntity(Required(op.Id, "id", op.Op), op.Label)), $"added entity '{op.Id}'"),
                "addattribute" => Apply(history, EntityEditing.AddAttribute(
                    model.Node(Required(op.Parent, "parent", op.Op)) ?? throw new InvalidOperationException($"unknown entity '{op.Parent}'"),
                    new EntityAttribute(NewItemId(), op.Kind ?? "string", Required(op.Id ?? op.Label, "id", op.Op))), $"added attribute to '{op.Parent}'"),
                "connectentities" => Apply(history, new AddEntityRelationshipCommand(new DiagramEdge
                {
                    From = Required(op.From, "from", op.Op), To = Required(op.To, "to", op.Op), Label = op.Label ?? "relates",
                    EntityRelationship = new EntityRelationship(),
                }), $"connected entity '{op.From}' to '{op.To}'"),
                _ => null,
            };
        }

        if (model.Sequence is { } sequence)
        {
            return verb switch
            {
                "addparticipant" => Apply(history, SequenceEditing.AddParticipant(new SequenceParticipant(
                    Required(op.Id, "id", op.Op),
                    Enum.TryParse<SequenceParticipantKind>(op.Kind, true, out var pk) ? pk : SequenceParticipantKind.Participant,
                    Alias: op.Label, BoxId: op.Parent)), $"added participant '{op.Id}'"),
                "sendmessage" => Apply(history, SequenceEditing.Insert(new SequenceMessage(
                    op.Id ?? NewItemId(), Required(op.From, "from", op.Op), Required(op.To, "to", op.Op),
                    op.Label ?? "", ArrowId: op.Kind ?? "arrow")), $"sent message '{op.From}' -> '{op.To}'"),
                _ => null,
            };
        }

        if (model.Chart is { } chart)
        {
            return (chart, verb) switch
            {
                (PieChart, "addslice") => Apply(history, ChartEditing.AddSlice(new PieSlice(
                    op.Id ?? ChartEditing.NewId(), Required(op.Label, "label", op.Op), op.Value ?? 10)), $"added slice '{op.Label}'"),
                (QuadrantChart, "addpoint") => Apply(history, ChartEditing.AddQuadrantPoint(new QuadrantPoint(
                    op.Id ?? ChartEditing.NewId(), Required(op.Label, "label", op.Op), op.X ?? 0.5, op.Y ?? 0.5)), $"added point '{op.Label}'"),
                (XyChart, "addseries") => Apply(history, ChartEditing.AddSeries(new XySeries(
                    op.Id ?? ChartEditing.NewId(),
                    string.Equals(op.Kind, "bar", StringComparison.OrdinalIgnoreCase) ? ChartSeriesKind.Bar : ChartSeriesKind.Line,
                    op.Label,
                    (op.Values ?? [1d, 2d, 3d]).Select(v => new ChartValue(ChartEditing.NewId(), v)).ToArray())), $"added series '{op.Label ?? "series"}'"),
                (RadarChart radar, "addaxis") => Apply(history, ChartEditing.AddRadarAxis(
                    new RadarAxis(Required(op.Id, "id", op.Op), op.Label),
                    radar.Curves.ToDictionary(c => c.Id, _ => op.Value ?? 1)), $"added axis '{op.Id}'"),
                (RadarChart radar, "addcurve") => Apply(history, ChartEditing.AddRadarCurve(new RadarCurve(
                    Required(op.Id, "id", op.Op), op.Label,
                    radar.Axes.Select((a, i) => new RadarValue(a.Id, op.Values is { Count: > 0 } vs && i < vs.Count ? vs[i] : op.Value ?? 1)).ToArray())), $"added curve '{op.Id}'"),
                _ => null,
            };
        }

        if (model.Outline is { } outline)
        {
            return verb switch
            {
                "addoutlinenode" => Apply(history, OutlineEditing.Add(
                    new OutlineNode(op.Id ?? OutlineEditing.NewId(), Required(op.Label, "label", op.Op), []),
                    op.Parent ?? (outline.Family == OutlineFamily.Mindmap ? outline.Roots.FirstOrDefault()?.Id : null)), $"added outline node '{op.Label}'"),
                _ => null,
            };
        }

        if (model.Temporal is { } temporal)
        {
            return verb switch
            {
                "addsection" => Apply(history, TemporalEditing.AddSection(
                    new TemporalSection(op.Id ?? TemporalEditing.NewId(), Required(op.Label, "label", op.Op))), $"added section '{op.Label}'"),
                "addperiod" when temporal.Family == TemporalFamily.Timeline => Apply(history, TemporalEditing.AddPeriod(
                    new TimelinePeriod(op.Id ?? TemporalEditing.NewId(), Required(op.Label, "label", op.Op), op.Parent, [])), $"added period '{op.Label}'"),
                "addevent" when temporal.Family == TemporalFamily.Timeline => Apply(history, TemporalEditing.AddEvent(
                    Required(op.Parent ?? temporal.Periods.LastOrDefault()?.Id, "parent", op.Op),
                    new TimelineEvent(op.Id ?? TemporalEditing.NewId(), Required(op.Label, "label", op.Op))), $"added event '{op.Label}'"),
                "addjourneytask" when temporal.Family == TemporalFamily.Journey => Apply(history, TemporalEditing.AddTask(
                    new JourneyTask(op.Id ?? TemporalEditing.NewId(), Required(op.Label, "label", op.Op), op.Parent,
                        (int)Math.Clamp(Math.Round(op.Value ?? 3), 1, 5), op.Ids ?? ["User"])), $"added journey task '{op.Label}'"),
                _ => null,
            };
        }

        if (model.Packet is not null && verb == "addpacketfield")
            return Apply(history, PacketEditing.Add(new PacketField(
                op.Id ?? NewItemId(), Required(op.Label, "label", op.Op), Math.Max(1, (int)Math.Round(op.Value ?? 8)))), $"added packet field '{op.Label}'");

        if (model.Kanban is { } kanban)
        {
            return verb switch
            {
                "addcolumn" => Apply(history, KanbanEditing.AddColumn(
                    new KanbanColumn(op.Id ?? NewItemId(), Required(op.Label, "label", op.Op), [])), $"added column '{op.Label}'"),
                "addcard" => Apply(history, KanbanEditing.AddCard(
                    ResolveKanbanColumn(kanban, op.Parent),
                    new KanbanCard(op.Id ?? NewItemId(), Required(op.Label, "label", op.Op))), $"added card '{op.Label}'"),
                _ => null,
            };
        }

        if (model.Requirements is { } requirements)
        {
            return verb switch
            {
                "addrequirement" => Apply(history, RequirementEditing.Add(new RequirementItem(
                    op.Id ?? NewItemId(), Required(op.Label, "label", op.Op),
                    Enum.TryParse<RequirementKind>(op.Kind, true, out var rk) ? rk : RequirementKind.Requirement)), $"added requirement '{op.Label}'"),
                "relaterequirements" => Apply(history, RequirementEditing.Connect(new RequirementRelation(
                    op.Id ?? NewItemId(), ResolveRequirement(requirements, Required(op.From, "from", op.Op)),
                    ResolveRequirement(requirements, Required(op.To, "to", op.Op)),
                    Enum.TryParse<RequirementRelationKind>(op.Kind, true, out var rrk) ? rrk : RequirementRelationKind.Satisfies)), $"related '{op.From}' -> '{op.To}'"),
                _ => null,
            };
        }

        if (model.GitDiagram is not null)
        {
            return verb switch
            {
                "addcommit" => Apply(history, GitDiagramEditing.Insert(new GitDiagramOperation(
                    NewItemId(), GitDiagramOperationKind.Commit)
                { CommitId = op.Id, Tags = op.Label is { Length: > 0 } tag ? [tag] : [] }), $"added commit '{op.Id ?? "commit"}'"),
                "addbranch" => Apply(history, GitDiagramEditing.Insert(new GitDiagramOperation(
                    NewItemId(), GitDiagramOperationKind.Branch) { Name = Required(op.Label ?? op.Id, "label", op.Op) }), $"added branch '{op.Label ?? op.Id}'"),
                "checkoutbranch" => Apply(history, GitDiagramEditing.Insert(new GitDiagramOperation(
                    NewItemId(), GitDiagramOperationKind.Checkout) { Name = Required(op.Label ?? op.Id, "label", op.Op) }), $"checked out '{op.Label ?? op.Id}'"),
                "mergebranch" => Apply(history, GitDiagramEditing.Insert(new GitDiagramOperation(
                    NewItemId(), GitDiagramOperationKind.Merge) { Name = Required(op.Label ?? op.Id, "label", op.Op) }), $"merged '{op.Label ?? op.Id}'"),
                _ => null,
            };
        }

        if (model.Sankey is not null && verb == "addflow")
            return Apply(history, SankeyEditing.AddFlow(
                Required(op.From, "from", op.Op), Required(op.To, "to", op.Op), op.Value ?? 1), $"added flow '{op.From}' -> '{op.To}'");

        if (model.Treemap is not null && verb == "addtreemapnode")
            return Apply(history, TreemapEditing.Add(new TreemapNode(
                op.Id ?? NewItemId(), Required(op.Label, "label", op.Op), op.Value, []), op.Parent), $"added treemap node '{op.Label}'");

        if (model.Blocks is not null && verb == "addblock")
        {
            var bk = Enum.TryParse<BlockItemKind>(op.Kind, true, out var parsed) ? parsed : BlockItemKind.Shape;
            var sourceId = bk == BlockItemKind.Space ? null : Required(op.Id ?? op.Label, "id", op.Op);
            return Apply(history, BlockDiagramEditing.Add(new BlockItem(NewItemId(), bk, [])
            {
                SourceId = sourceId, Label = bk == BlockItemKind.Space ? null : op.Label ?? sourceId,
                Span = Math.Max(1, (int)Math.Round(op.Value ?? 1)),
                Arrows = bk == BlockItemKind.Arrow ? BlockArrowDirections.Right : BlockArrowDirections.None,
            }, op.Parent), $"added block '{sourceId ?? "space"}'");
        }

        if (model.Architecture is { } arch)
        {
            return verb switch
            {
                "addarchitecturegroup" => Apply(history, ArchitectureDiagramEditing.AddGroup(
                    new ArchitectureGroup(NewItemId(), Required(op.Id, "id", op.Op))
                    { Label = op.Label ?? op.Id, Icon = op.Shape ?? "cloud", ParentId = ResolveArchGroup(arch, op.Parent) }), $"added architecture group '{op.Id}'"),
                "addservice" => Apply(history, ArchitectureDiagramEditing.AddNode(
                    new ArchitectureNode(NewItemId(), Required(op.Id, "id", op.Op),
                        string.Equals(op.Kind, "junction", StringComparison.OrdinalIgnoreCase) ? ArchitectureNodeKind.Junction : ArchitectureNodeKind.Service)
                    { Label = op.Label ?? op.Id, Icon = op.Shape ?? "server", GroupId = ResolveArchGroup(arch, op.Parent) }), $"added service '{op.Id}'"),
                _ => null,
            };
        }

        if (model.C4 is { } c4)
        {
            return verb switch
            {
                "addc4element" => Apply(history, C4DiagramEditing.AddElement(new C4Element(
                    NewItemId(), Required(op.Id, "id", op.Op), op.Label ?? op.Id!,
                    Enum.TryParse<C4ElementLevel>(op.Kind, true, out var cl) ? cl : C4ElementLevel.System)
                { ParentId = op.Parent is null ? null : c4.Elements.FirstOrDefault(e => e.Id == op.Parent || e.Alias == op.Parent)?.Id ?? op.Parent }), $"added C4 element '{op.Id}'"),
                "connectc4" => Apply(history, C4DiagramEditing.AddRelationship(new C4Relationship(
                    NewItemId(), ResolveC4(c4, Required(op.From, "from", op.Op)),
                    ResolveC4(c4, Required(op.To, "to", op.Op)), op.Label ?? "Uses")), $"connected C4 '{op.From}' -> '{op.To}'"),
                _ => null,
            };
        }

        if (model.Gantt is { } gantt)
        {
            var context = new GanttEvaluationContext(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc, CultureInfo.InvariantCulture);
            return verb switch
            {
                "addganttsection" => Apply(history, GanttDiagramEditing.AddSection(
                    new GanttSection(NewItemId(), Required(op.Label, "label", op.Op)), context), $"added Gantt section '{op.Label}'"),
                "addgantttask" => ApplyGanttTask(history, gantt, op, context),
                _ => null,
            };
        }

        if (model.Wardley is { } wardley)
        {
            return verb switch
            {
                "addwardleycomponent" => Apply(history, WardleyEditing.AddComponent(new WardleyComponent(
                    op.Id ?? NewItemId(), Required(op.Label ?? op.Id, "label", op.Op), op.X ?? 0.5) { Visibility = op.Y ?? 0.5 }), $"added component '{op.Label ?? op.Id}'"),
                "connectwardley" => Apply(history, WardleyEditing.AddLink(new WardleyLink(
                    NewItemId(), ResolveWardley(wardley, Required(op.From, "from", op.Op)),
                    ResolveWardley(wardley, Required(op.To, "to", op.Op)), WardleyLinkKind.Dependency, op.Label ?? "")), $"connected '{op.From}' -> '{op.To}'"),
                _ => null,
            };
        }

        if (model.Ishikawa is not null)
        {
            return verb switch
            {
                "setproblem" => Apply(history, IshikawaEditing.SetProblem(Required(op.Label, "label", op.Op)), $"set problem '{op.Label}'"),
                "addcause" => Apply(history, IshikawaEditing.AddCause(
                    new IshikawaCause(op.Id ?? NewItemId(), Required(op.Label, "label", op.Op), []), op.Parent), $"added cause '{op.Label}'"),
                _ => null,
            };
        }

        if (model.Cynefin is not null && verb == "addcynefinitem")
            return Apply(history, CynefinEditing.AddItem(new CynefinItem(
                op.Id ?? NewItemId(),
                Enum.TryParse<CynefinDomain>(op.Kind, true, out var domain) ? domain : CynefinDomain.Complex,
                Required(op.Label, "label", op.Op))), $"added Cynefin item '{op.Label}'");

        if (model.Venn is { } venn)
        {
            return verb switch
            {
                "addvennset" => Apply(history, VennEditing.AddSet(new VennSet(
                    NewItemId(), Required(op.Id, "id", op.Op), Label: op.Label, Size: op.Value ?? 10)), $"added Venn set '{op.Id}'"),
                "addvennoverlap" => Apply(history, VennEditing.AddOverlap(new VennOverlap(
                    NewItemId(),
                    (op.Ids ?? throw new ArgumentException("addVennOverlap requires 'ids'"))
                        .Select(s => venn.Sets.FirstOrDefault(v => v.Id == s || v.Name == s)?.Id ?? s).ToArray(),
                    op.Label, op.Value)), "added Venn overlap"),
                _ => null,
            };
        }

        if (model.Railroad is not null && verb == "addgrammarrule")
        {
            var name = Required(op.Id, "id", op.Op);
            return Apply(history, RailroadEditing.AddRule(new RailroadRule(
                NewItemId(), name, new RailroadExpression(NewItemId(), RailroadExpressionKind.Terminal, op.Label ?? name, []))), $"added rule '{name}'");
        }

        if (model.Swimlane is { } swimlane)
        {
            return verb switch
            {
                "addlane" => Apply(history, SwimlaneEditing.AddGroup(new SwimlaneGroup(
                    NewItemId(), Required(op.Id, "id", op.Op), op.Label ?? op.Id!)), $"added lane '{op.Id}'"),
                "addlanestep" => Apply(history, SwimlaneEditing.AddNode(new SwimlaneNode(
                    NewItemId(), Required(op.Id, "id", op.Op), op.Label ?? op.Id!,
                    GroupId: ResolveSwimlaneGroup(swimlane, op.Parent))), $"added step '{op.Id}'"),
                _ => null,
            };
        }

        if (model.UseCase is { } useCase)
        {
            return verb switch
            {
                "addactor" => Apply(history, UseCaseEditing.AddNode(new UseCaseNode(
                    NewItemId(), Required(op.Id, "id", op.Op), UseCaseNodeKind.Actor, new UseCaseText(op.Label ?? op.Id!))), $"added actor '{op.Id}'"),
                "addusecase" => Apply(history, UseCaseEditing.AddNode(new UseCaseNode(
                    NewItemId(), Required(op.Id, "id", op.Op), UseCaseNodeKind.UseCase, new UseCaseText(op.Label ?? op.Id!))
                { BoundaryId = op.Parent is null ? null : useCase.Boundaries.FirstOrDefault(b => b.Id == op.Parent || b.SourceId == op.Parent)?.Id ?? op.Parent }), $"added use case '{op.Id}'"),
                "addsystemboundary" => Apply(history, UseCaseEditing.AddBoundary(new UseCaseBoundary(
                    NewItemId(), Required(op.Id, "id", op.Op), new UseCaseText(op.Label ?? op.Id!))), $"added boundary '{op.Id}'"),
                _ => null,
            };
        }

        if (model.AgentFlow is { } agentFlow && verb == "addagentelement")
        {
            var afk = Enum.TryParse<AgentFlowElementKind>(op.Kind, true, out var parsed) ? parsed : AgentFlowElementKind.Node;
            var sid = Required(op.Id, "id", op.Op);
            return Apply(history, AgentFlowEditing.AddElement(new AgentFlowElement(NewItemId(), sid, afk, op.Label ?? sid)
            {
                ParentId = op.Parent is null ? null : agentFlow.Elements.FirstOrDefault(e => e.Id == op.Parent || e.SourceId == op.Parent)?.Id ?? op.Parent,
                Metadata = afk == AgentFlowElementKind.Node ? new JsonObject { ["shape"] = op.Shape ?? "task" } : new(),
            }), $"added agent element '{sid}'");
        }

        if (model.EventModeling is { } eventModeling && verb == "addtimeframe")
        {
            var number = 1;
            while (eventModeling.Frames.Any(f => f.Number == number.ToString(CultureInfo.InvariantCulture))) number++;
            var efk = Enum.TryParse<EventEntityKind>(op.Kind, true, out var parsed) ? parsed : EventEntityKind.UserInterface;
            return Apply(history, EventModelingEditing.AddFrame(new EventFrame(
                NewItemId(), op.Id ?? number.ToString(CultureInfo.InvariantCulture), efk, Required(op.Label, "label", op.Op))), $"added timeframe '{op.Label}'");
        }

        if (model.Zen is { } zen)
        {
            return verb switch
            {
                "addzenparticipant" => Apply(history, ZenEditing.AddParticipant(new ZenParticipant(
                    NewItemId(), Required(op.Id, "id", op.Op), op.Label,
                    Enum.TryParse<ZenParticipantKind>(op.Kind, true, out var zk) ? zk : ZenParticipantKind.Participant)
                { Declared = true }), $"added ZenUML participant '{op.Id}'"),
                "addzencall" => Apply(history, ZenEditing.AddStatement(new ZenStatement(NewItemId(), ZenStatementKind.Call)
                {
                    From = op.From is null ? null : zen.Participants.FirstOrDefault(p => p.Id == op.From || p.SourceId == op.From)?.Id ?? op.From,
                    To = zen.Participants.FirstOrDefault(p => p.Id == op.To || p.SourceId == op.To)?.Id ?? Required(op.To, "to", op.Op),
                    Text = Required(op.Label, "label", op.Op), Arguments = "",
                }), $"added ZenUML call '{op.Label}'"),
                _ => null,
            };
        }

        return null;
    }

    private static string Apply(EditHistory history, IEditCommand command, string message)
    {
        history.Apply(command);
        return message;
    }

    private static string ApplyGanttTask(EditHistory history, GanttDiagramDocument gantt, DiagramOperation op, GanttEvaluationContext context)
    {
        var previous = gantt.Tasks.LastOrDefault();
        GanttStartSpec start = previous?.SourceId is { Length: > 0 } ? new GanttStartSpec.After([previous.Id])
            : new GanttStartSpec.Date(Parsing.GanttDateCodec.Format(context.ReferenceInstant, gantt.DateFormat, context, start: true));
        var label = Required(op.Label, "label", op.Op);
        var sectionId = op.Parent is null ? gantt.Sections.LastOrDefault()?.Id
            : gantt.Sections.FirstOrDefault(s => s.Id == op.Parent || s.Label == op.Parent)?.Id ?? op.Parent;
        return Apply(history, GanttDiagramEditing.AddTask(new GanttTask(
            NewItemId(), label, start, new GanttEndSpec.Duration(Math.Max(1, op.Value ?? 1), GanttDurationUnit.Day))
        { SourceId = op.Id ?? label.Replace(' ', '_'), SectionId = sectionId }, context), $"added Gantt task '{label}'");
    }

    private static string ResolveKanbanColumn(KanbanDocument board, string? parent) =>
        (parent is null ? board.Columns.FirstOrDefault()?.Id
            : board.Columns.FirstOrDefault(c => c.Id == parent || c.SourceId == parent || c.Label == parent)?.Id)
        ?? throw new InvalidOperationException("Add or specify an existing Kanban column.");

    private static string ResolveRequirement(RequirementDocument d, string key) =>
        d.Items.FirstOrDefault(i => i.Id == key || i.Name == key)?.Id
        ?? throw new InvalidOperationException($"unknown requirement '{key}'");

    private static string? ResolveArchGroup(ArchitectureDiagramDocument arch, string? key) =>
        key is null ? null : arch.Groups.FirstOrDefault(g => g.Id == key || g.SourceId == key)?.Id ?? key;

    private static string ResolveC4(C4DiagramDocument c4, string key) =>
        c4.Elements.FirstOrDefault(e => e.Id == key || e.Alias == key)?.Id
        ?? throw new InvalidOperationException($"unknown C4 element '{key}'");

    private static string ResolveWardley(WardleyDiagramDocument d, string key) =>
        d.Components.FirstOrDefault(c => c.Id == key || c.Name == key)?.Id
        ?? throw new InvalidOperationException($"unknown Wardley component '{key}'");

    private static string? ResolveSwimlaneGroup(SwimlaneDiagramDocument d, string? key) =>
        key is null ? d.Groups.FirstOrDefault()?.Id
        : d.Groups.FirstOrDefault(g => g.Id == key || g.SourceId == key || g.Label == key)?.Id ?? key;
}
