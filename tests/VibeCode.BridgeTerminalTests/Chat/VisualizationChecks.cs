using VibeCode.Services;
using VibeCode.UI;

internal static partial class Program
{
    private static string VisualizeReference(string path, string? mode = null) =>
        "\uE200visualize\uE202{\"path\":\"" + path.Replace('\\', '/') + "\""
        + (mode is null ? "" : ",\"mode\":\"" + mode + "\"") + "}\uE201";

    private static void VerifyVisualizationReferences()
    {
        // The end of the Codex reply that showed boxes instead of its slider.
        const string prose = "An LED is a good example. Drag the slider to see the on-time change while the cycle length stays fixed.";
        var reply = prose + "\n\n" + VisualizeReference("C:/Users/example/output/pulse-width-modulation.html");
        var shown = VisualizationContent.Extract(reply, out var found);
        Check("a visualize reference is lifted out of the reply and read", found.Count == 1
            && found[0].Path == @"C:\Users\example\output\pulse-width-modulation.html" && !found[0].Wide
            && found[0].Title == "Pulse Width Modulation" && shown == prose);
        Check("no private-use delimiter is left to draw as a box", !shown.Any(c => c is >= '\uE000' and <= '\uF8FF'));
        VisualizationContent.Extract(VisualizeReference("C:/x/flame-chart.html", "wide"), out var wide);
        Check("wide mode is read", wide.Single().Wide);
        var twice = VisualizationContent.Extract(
            "A\n" + VisualizeReference("C:/x/a.html") + "\nB\n" + VisualizeReference("C:/x/a.html"), out var once);
        Check("the same visualization referenced twice gets one card", once.Count == 1 && twice == "A\n\nB");
        const string unreadable = "Keep this: \uE200visualize\uE202{not json}\uE201";
        Check("a reference that cannot be read stays in the text",
            VisualizationContent.Extract(unreadable, out var none) == unreadable && none.Count == 0);
        Check("ordinary text is untouched",
            VisualizationContent.Extract("plain **markdown**\n", out var plain) == "plain **markdown**\n" && plain.Count == 0);
        var partial = VisualizationContent.ExtractStreaming(prose + "\n\n\uE200visualize\uE202{\"path\":\"C:/x/pulse", out var pending);
        Check("a reference still streaming in is hidden until it is complete", partial == prose && pending.Count == 0);

        var item = new TextItem { Text = reply };
        Check("the reply renders without the reference and offers one visualization", item.RenderText == prose
            && item.HasVisualizations && item.Visualizations.Single().Title == "Pulse Width Modulation");
        Check("the reply itself keeps the reference, for Copy and anything that rereads the turn", item.Text == reply);
        Check("a reply without one offers none", !new TextItem { Text = prose }.HasVisualizations);

        var (_, owner) = Team("visualization-terminal", 1, "codex");
        var row = (VibeCode.Terminal.TerminalRow)typeof(VibeCode.Terminal.TerminalSession).GetMethod("Present", Flags)!
            .Invoke(null, [owner[0], item])!;
        Check("the Vibe Code Terminal names the visualization and its file instead of drawing boxes", row.Text ==
            prose + "\nVisualization: Pulse Width Modulation - open it in /desktop or at C:\\Users\\example\\output\\pulse-width-modulation.html");
    }
}
