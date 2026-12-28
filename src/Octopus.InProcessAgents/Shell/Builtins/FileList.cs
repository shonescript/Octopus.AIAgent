using System.Globalization;

namespace Octopus.FreeHand.Shell;

internal static partial class FileCommands
{
    private sealed class ListingOptions
    {
        internal bool Hidden { get; set; }
        internal bool Dots { get; set; }
        internal bool Details { get; set; }
        internal bool Human { get; set; }
        internal bool Reverse { get; set; }
        internal bool Directory { get; set; }
        internal bool TimeSort { get; set; }
    }

    private static ShellCommand? PlanList(string[] args)
    {
        var options = new ListingOptions();
        var index = 1;
        while (index < args.Length && args[index].StartsWith('-') && args[index] != "--")
        {
            var flags = args[index++].AsSpan(1);
            if (flags.IsEmpty) return null;
            foreach (var flag in flags)
            {
                switch (flag)
                {
                    case '1': break;
                    case 'a' or 'A':
                        options.Hidden = true;
                        options.Dots = flag == 'a';
                        break;
                    case 'd': options.Directory = true; break;
                    case 'l': options.Details = true; break;
                    case 'h': options.Human = true; break;
                    case 'r': options.Reverse = true; break;
                    case 't': options.TimeSort = true; break;
                    default: return null;
                }
            }
        }
        if (index == args.Length - 1 && args[index] == "--") index++;
        if (index < args.Length && !HasFile(args, index)) return null;
        if (options.Details && (!ShellContext.IsGitBash || GitBashAccount.Value is null)) return null;
        var operand = index == args.Length ? "." : args[^1];
        return context => List(context, operand, options);
    }

    private static int List(ShellContext context, string operand, ListingOptions options)
    {
        context.Token.ThrowIfCancellationRequested();
        try
        {
            var path = context.ResolvePath(operand);
            var attributes = File.GetAttributes(path);
            var directory = (attributes & FileAttributes.Directory) != 0;
            var enumerate = directory && !options.Directory && (!options.Details || (attributes & FileAttributes.ReparsePoint) == 0);
            if (!enumerate)
            {
                if (options.Details)
                {
                    var info = directory ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
                    WriteDetails(context, [ReadEntry(info, operand)], options.Human, total: false);
                }
                else
                {
                    context.WriteLine(operand);
                }
                return 0;
            }

            if (!options.Details && !options.TimeSort)
            {
                var names = new List<string>();
                if (options.Dots) names.AddRange([".", ".."]);
                foreach (var item in System.IO.Directory.EnumerateFileSystemEntries(path))
                {
                    context.Token.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(item);
                    if (options.Hidden || !name.StartsWith('.')) names.Add(name);
                }
                names.Sort(StringComparer.Ordinal);
                if (options.Reverse) names.Reverse();
                foreach (var name in names) context.WriteLine(name);
                return 0;
            }

            var entries = new List<ListingEntry>();
            var root = new DirectoryInfo(path);
            if (options.Dots)
            {
                Add(root, ".");
                Add(root.Parent ?? root, "..");
            }
            foreach (var entry in root.EnumerateFileSystemInfos())
            {
                context.Token.ThrowIfCancellationRequested();
                if (options.Hidden || !entry.Name.StartsWith('.')) Add(entry, entry.Name);
            }
            entries.Sort((left, right) =>
            {
                var byTime = options.TimeSort ? right.Modified.CompareTo(left.Modified) : 0;
                return byTime != 0 ? byTime : string.CompareOrdinal(left.Name, right.Name);
            });
            if (options.Reverse) entries.Reverse();
            if (options.Details)
            {
                WriteDetails(context, entries, options.Human, total: true);
            }
            else
            {
                foreach (var entry in entries) context.WriteLine(entry.Name);
            }
            return 0;

            void Add(FileSystemInfo info, string name) => entries.Add(options.Details
                ? ReadEntry(info, name)
                : new ListingEntry(name, options.TimeSort ? info.LastWriteTime : default));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            context.ErrorLine($"ls: cannot access '{operand}': {Reason(error)}");
            return 2;
        }
    }

    private readonly record struct ListingEntry(string Name, DateTime Modified, string Mode = "", long Length = 0,
        long Allocation = 0, uint Links = 1);

    private static void WriteDetails(ShellContext context, List<ListingEntry> entries, bool human, bool total)
    {
        var now = context.Now.LocalDateTime;
        // GNU ls uses half a mean Gregorian year as the boundary for showing the year instead of the time.
        var threshold = now.AddSeconds(-15_778_476);
        var sizes = new string[entries.Count];
        var sizeWidth = 0;
        var linkWidth = 1;
        var allocation = 0L;
        for (var i = 0; i < entries.Count; i++)
        {
            context.Token.ThrowIfCancellationRequested();
            var entry = entries[i];
            sizes[i] = DisplaySize(entry.Length, human);
            sizeWidth = Math.Max(sizeWidth, sizes[i].Length);
            linkWidth = Math.Max(linkWidth, entry.Links.ToString(CultureInfo.InvariantCulture).Length);
            allocation += entry.Allocation;
        }
        if (total) context.WriteLine("total " + DisplaySize(human ? allocation : allocation / 1024, human));
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var date = entry.Modified;
            var recent = date > threshold && date <= now;
            var month = date.ToString("MMM", CultureInfo.InvariantCulture);
            var day = date.Day.ToString(CultureInfo.InvariantCulture).PadLeft(2);
            var time = date.ToString(recent ? "HH:mm" : " yyyy", CultureInfo.InvariantCulture);
            var links = entry.Links.ToString(CultureInfo.InvariantCulture).PadLeft(linkWidth);
            context.WriteLine($"{entry.Mode} {links} {GitBashAccount.Value} {sizes[i].PadLeft(sizeWidth)} {month} {day} {time} {entry.Name}");
        }
    }

    private static string DisplaySize(long bytes, bool human)
    {
        if (!human || bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture);
        var value = (decimal)bytes;
        var unit = 0;
        do
        {
            value /= 1024;
            unit++;
        } while (value > 1023);
        var tenths = Math.Ceiling(value * 10);
        return (tenths < 100 ? (tenths / 10).ToString("F1", CultureInfo.InvariantCulture)
            : Math.Ceiling(value).ToString(CultureInfo.InvariantCulture)) + "BKMGTPE"[unit];
    }
}
