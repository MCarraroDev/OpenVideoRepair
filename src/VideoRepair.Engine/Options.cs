using System.Globalization;
using System.Text;

namespace VideoRepair.Engine;

internal enum Level { Error = 20, Warning = 30, Notice = 40, Info = 50, Debug = 60, Trace = 70 }

internal sealed class Logger(Level level, Action<string>? sink) : IDisposable
{
    private StreamWriter? _file;

    public bool OpenFile(string path)
    {
        try
        {
            _file = new StreamWriter(path, false, new UTF8Encoding(false)) { AutoFlush = true };
            return true;
        }
        catch (Exception e) when (Engine.IsFileError(e))
        {
            return false;
        }
    }

    public bool On(Level l) => l <= level;

    public void Log(Level l, string msg)
    {
        if (!On(l)) return;
        string line = $"[{l switch { Level.Error => "ERROR", Level.Warning => "WARNING", Level.Notice => "NOTICE", Level.Debug => "DEBUG", Level.Trace => "TRACE", _ => "INFO" }}] {msg}";
        sink?.Invoke(line);
        _file?.WriteLine(line);
    }

    public void Dispose() => _file?.Dispose();
}

/// <summary>movdump command line: same names, kinds and error messages as the Python clone.</summary>
internal sealed class Options
{
    private enum Kind { Flag, Str, Int, Float }

    private static readonly Dictionary<string, Kind> Spec = BuildSpec();
    private readonly Dictionary<string, object> _values = [];

    private static Dictionary<string, Kind> BuildSpec()
    {
        var spec = new Dictionary<string, Kind>();
        void Add(Kind kind, string names)
        {
            foreach (var n in names.Split(' ')) spec.Add(n, kind);
        }
        Add(Kind.Str, "i ref o ov oa key vf af");
        Add(Kind.Int, "v entropy start stop startofs stopofs simcorr corrlvl save fw fh at ar ac ab pcmcut");
        Add(Kind.Float, "fps");
        Add(Kind.Flag, "nfd log verify verout atomdump qtrc auto single strictfnc noctts canonrepi canoncrm canoncrmleading "
            + "canoncrmnotailfade pcm aac dump sim test check dump4 dumpqt refprio");
        return spec;
    }

    public static Options? Parse(IReadOnlyList<string> argv, out string? error)
    {
        var o = new Options();
        error = null;
        for (int i = 0; i < argv.Count; i++)
        {
            string tok = argv[i];
            if (!tok.StartsWith('-'))
            {
                error = $"ERROR : Unexpected parameter {tok}!";
                return null;
            }
            string name = tok[1..];
            if (!Spec.TryGetValue(name, out var kind))
            {
                error = $"ERROR : Unknown option -{name}!";
                return null;
            }
            if (kind == Kind.Flag)
            {
                o._values[name] = true;
                continue;
            }
            if (i + 1 >= argv.Count || argv[i + 1].StartsWith('-'))
            {
                error = $"ERROR : Option -{name} expects parameter!";
                return null;
            }
            string raw = argv[++i];
            object? value = kind switch
            {
                Kind.Int => TryInt(raw, out long n) ? n : null,
                Kind.Float => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) ? d : null,
                _ => raw,
            };
            if (value is null)
            {
                error = $"ERROR : Option -{name} parameter in wrong format ({raw})!";
                return null;
            }
            o._values[name] = value;
        }
        if (o.Flag("canoncrmleading")) o._values["canoncrm"] = true;
        return o;
    }

    public bool Flag(string name) => _values.ContainsKey(name);
    public string Str(string name) => _values.TryGetValue(name, out var v) ? (string)v : "";
    public double Num(string name) => _values.TryGetValue(name, out var v) ? (double)v : 0;
    public int Int(string name) => (int)Math.Min(Long(name), int.MaxValue);
    public long Long(string name) => _values.TryGetValue(name, out var v) ? (long)v : 0;

    /// <summary>Python int(raw, 0): decimal, 0x, 0o, 0b; "010" is rejected.</summary>
    private static bool TryInt(string raw, out long value)
    {
        value = 0;
        var s = raw.AsSpan().Trim();
        if (s.StartsWith("+")) s = s[1..];
        int radix = s.Length > 2 && s[0] == '0' ? (s[1] | 32) switch { 'x' => 16, 'o' => 8, 'b' => 2, _ => 10 } : 10;
        if (radix != 10) s = s[2..];
        else if (s.StartsWith("0") && s.ContainsAnyExcept('0')) return false;
        if (s.IsEmpty) return false;
        foreach (char c in s)
        {
            int d = c <= '9' ? c - '0' : (c | 32) - 'a' + 10;
            if (d < 0 || d >= radix || value > (long.MaxValue - d) / radix) return false;
            value = value * radix + d;
        }
        return true;
    }
}
