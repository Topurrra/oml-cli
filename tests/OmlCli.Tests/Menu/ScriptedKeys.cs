using OmlCli.Menu;
namespace OmlCli.Tests.Menu;

// Keys from a script: "Down Down Enter Esc q t:hello". A word of one character is that key; t:<text> types
// the text; Space, Enter, Esc, Up, Down, Left, Right, Home, End, Back, Del, CtrlC are the named keys.
internal sealed class ScriptedKeys : IKeys
{
    readonly Queue<ConsoleKeyInfo> queue = new();
    public ScriptedKeys(string script)
    {
        foreach (var word in script.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.StartsWith("t:")) { foreach (var c in word[2..]) queue.Enqueue(Char(c)); }
            else if (word.Length == 1) queue.Enqueue(Char(word[0]));
            else queue.Enqueue(word switch
            {
                "Space" => Char(' '),
                "CtrlC" => new ConsoleKeyInfo('\x03', ConsoleKey.C, false, false, true),
                _ => new ConsoleKeyInfo('\0', Enum.Parse<ConsoleKey>(word switch { "Esc" => "Escape", "Up" => "UpArrow", "Down" => "DownArrow", "Left" => "LeftArrow", "Right" => "RightArrow", "Back" => "Backspace", "Del" => "Delete", _ => word }), false, false, false),
            });
        }
    }
    public int Left => queue.Count;
    static ConsoleKeyInfo Char(char c) => new(c, c == ' ' ? ConsoleKey.Spacebar : char.IsAsciiLetter(c) ? Enum.Parse<ConsoleKey>(char.ToUpperInvariant(c).ToString()) : ConsoleKey.NoName, false, false, false);
    public ConsoleKeyInfo Read() => queue.Count > 0 ? queue.Dequeue() : throw new InvalidOperationException("the script of keys ran out");
}
