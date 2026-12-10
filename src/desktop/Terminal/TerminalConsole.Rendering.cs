using System.Text;

namespace VibeCode.Terminal;

public sealed partial class TerminalConsole
{
    private string[] _paintedRows = [];
    private int _paintedWidth, _paintedHeight;
    private (int Row, int Column, bool Visible) _paintedCursor;

    private void DrawAnonMode()
    {
        var frame = Enumerable.Repeat("\u001b[K", _height).ToList();
        frame[0] = Green + Fit("VIBE CODE TERMINAL - Anon mode", _width - 1) + "\u001b[K";
        if (_height > 2) frame[2] = Text + Fit("This conversation is temporarily hidden.", _width - 1) + "\u001b[K";
        if (_height > 3) frame[3] = Muted + Fit("Press Esc for the desktop to start a new chat or turn Anon mode off.", _width - 1) + "\u001b[K";
        PaintFrame(frame, 1, 1, false);
    }

    private void PaintFrame(List<string> frame, int cursorRow, int cursorColumn, bool cursorVisible)
    {
        var resized = _paintedWidth != _width || _paintedHeight != _height;
        var output = new StringBuilder();
        var painting = false;
        for (var row = 0; row < frame.Count; row++)
        {
            if (!resized && row < _paintedRows.Length && frame[row] == _paintedRows[row]) continue;
            if (!painting) { output.Append("\u001b[?25l"); painting = true; }
            // Absolute positions avoid newline scrolling. Write replacement text before clearing its old tail,
            // and never clear unchanged history: a keypress normally paints only the composer.
            output.Append("\u001b[").Append(row + 1).Append(";1H\u001b[0m\u001b[40m").Append(frame[row]);
        }
        var cursor = (cursorRow, cursorColumn, cursorVisible);
        if (painting || cursor != _paintedCursor)
        {
            output.Append("\u001b[").Append(cursorRow).Append(';').Append(cursorColumn).Append('H');
            output.Append(cursorVisible ? "\u001b[?25h" : "\u001b[?25l");
        }
        if (output.Length == 0) return;
        Console.Write(output.ToString());
        _paintedRows = frame.ToArray();
        _paintedWidth = _width; _paintedHeight = _height; _paintedCursor = cursor;
    }
}
