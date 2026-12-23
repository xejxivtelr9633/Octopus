using System.Text;

namespace Octopus.Platform;

/// <summary>
/// One line a running program wrote. <see cref="IsTransient"/>: it ended with a bare carriage return, so the program is
/// going to draw over it (a progress bar) and the next line of the same program replaces it.
/// </summary>
public readonly record struct ProcessOutputLine(string Text, bool IsTransient);

/// <summary>Cuts output that arrives in arbitrary chunks into lines, for <c>\n</c>, <c>\r\n</c> and progress bars (<c>\r</c>).</summary>
public sealed class OutputLineSplitter(Action<ProcessOutputLine> onLine)
{
    /// <summary>A program that never ends its line must not grow the buffer without bound.</summary>
    private const int MaxLineLength = 8192;

    private readonly StringBuilder _line = new();
    private bool _carriageReturn;

    public void Write(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            // Whether \r ends the line or only starts it over is known from the character after it.
            if (_carriageReturn)
            {
                _carriageReturn = false;
                Emit(isTransient: c != '\n');
                if (c == '\n') continue;
            }

            if (c == '\r')
            {
                _carriageReturn = true;
            }
            else if (c == '\n')
            {
                Emit(isTransient: false);
            }
            else
            {
                _line.Append(c);
                if (_line.Length >= MaxLineLength) Emit(isTransient: false);
            }
        }
    }

    /// <summary>Reports a last line that did not end with a line break.</summary>
    public void Complete()
    {
        _carriageReturn = false;
        Emit(isTransient: false);
    }

    private void Emit(bool isTransient)
    {
        if (_line.Length == 0) return;
        var text = _line.ToString();
        _line.Clear();
        onLine(new ProcessOutputLine(text, isTransient));
    }
}
