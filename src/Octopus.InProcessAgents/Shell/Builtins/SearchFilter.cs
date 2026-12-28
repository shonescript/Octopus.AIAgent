using LibGit2Sharp;
using Octopus.FileSystem;

namespace Octopus.FreeHand.Shell;

internal static partial class SearchCommands
{
    private static bool AddType(HashSet<string> extensions, string type)
    {
        string[]? names = type switch
        {
            "cs" or "csharp" => [".cs"],
            "csproj" => [".csproj"],
            "css" => [".css", ".scss"],
            "csv" => [".csv"],
            "dart" => [".dart"],
            "fsharp" => [".fs", ".fsi", ".fsx"],
            "go" => [".go"],
            "html" => [".ejs", ".htm", ".html"],
            "java" => [".java", ".jsp", ".jspx", ".properties"],
            "js" => [".cjs", ".js", ".jsx", ".mjs", ".vue"],
            "json" => [".json", ".sarif", "composer.lock"],
            "kotlin" => [".kt", ".kts"],
            "lua" => [".lua"],
            "markdown" or "md" => [".markdown", ".md", ".mdown", ".mdwn", ".mdx", ".mkd", ".mkdn"],
            "py" or "python" => [".py", ".pyi"],
            "rust" => [".rs"],
            "sql" => [".psql", ".sql"],
            "swift" => [".swift"],
            "toml" => [".toml", "Cargo.lock"],
            "ts" => [".cts", ".mts", ".ts", ".tsx"],
            "txt" => [".txt"],
            "vue" => [".vue"],
            "xml" => [".dtd", ".rng", ".sch", ".xhtml", ".xjb", ".xml", ".xml.dist", ".xsd", ".xsl", ".xslt"],
            "yaml" => [".yaml", ".yml"],
            _ => null,
        };
        if (names is null) return false;
        extensions.UnionWith(names);
        return true;
    }

    private sealed class SearchFilter(string workingDirectory, RipgrepOptions options) : IDisposable
    {
        private sealed record Rule(PathGlob Glob, bool Include, bool DirectoryOnly, bool Preferred, string Directory, int Depth);

        private readonly (PathGlob Pattern, bool Include)[] _globs = options.Globs.Select(pattern =>
            (new PathGlob(pattern.TrimStart('!'), false), !pattern.StartsWith('!'))).ToArray();
        private readonly bool _hasInclude = options.Globs.Exists(static glob => !glob.StartsWith('!'));
        private readonly List<Rule> _rules = [];
        private Repository? _repository;

        public void Dispose() => _repository?.Dispose();

        internal void Enter(Entry directory)
        {
            if (options.NoIgnore) return;
            if (directory.Depth == 0)
            {
                var ancestors = new Stack<string>();
                for (var parent = directory.Path; parent is not null; parent = Path.GetDirectoryName(parent))
                {
                    if (_repository is null && Path.Exists(Path.Combine(parent, ".git"))) _repository = new Repository(parent);
                    if (parent != directory.Path) ancestors.Push(parent);
                }
                foreach (var ancestor in ancestors) ReadRules(ancestor, -1);
            }
            ReadRules(directory.Path, directory.Depth);
        }

        private void ReadRules(string directory, int depth)
        {
            Read(".ignore", false);
            Read(".rgignore", true);

            void Read(string name, bool preferred)
            {
                var path = Path.Combine(directory, name);
                if (!File.Exists(path)) return;
                foreach (var line in File.ReadLines(path))
                {
                    var pattern = line.TrimEnd();
                    if (pattern.Length == 0 || pattern.StartsWith('#')) continue;
                    var include = pattern.StartsWith('!');
                    if (include) pattern = pattern[1..];
                    var directoryOnly = pattern.EndsWith('/');
                    _rules.Add(new(new PathGlob(pattern.TrimEnd('/'), false), include, directoryOnly, preferred, directory, depth));
                }
            }
        }

        internal bool Include(Entry entry)
        {
            // The walk is depth-first. Rules leave scope before the first sibling of their directory.
            while (_rules.Count > 0 && _rules[^1].Depth >= entry.Depth) _rules.RemoveAt(_rules.Count - 1);
            if (_globs.Length > 0)
            {
                var relative = Path.GetRelativePath(workingDirectory, entry.Path);
                for (var i = _globs.Length - 1; i >= 0; i--)
                {
                    if (_globs[i].Pattern.IsMatch(relative)) return _globs[i].Include;
                }
                if (!entry.IsDirectory && _hasInclude) return false;
            }
            if (!entry.IsDirectory && options.Extensions.Count > 0 && !options.Extensions.Contains(Path.GetExtension(entry.Name))
                && !options.Extensions.Contains(entry.Name)
                && !(options.Extensions.Contains(".xml.dist") && entry.Name.EndsWith(".xml.dist", StringComparison.Ordinal)))
            {
                return false;
            }
            // .rgignore has higher precedence than .ignore, even when the latter is more local.
            Rule? match = null;
            foreach (var rule in _rules)
            {
                if ((rule.DirectoryOnly && !entry.IsDirectory) || (match is { Preferred: true } && !rule.Preferred)) continue;
                if (rule.Glob.IsMatch(Path.GetRelativePath(rule.Directory, entry.Path))) match = rule;
            }
            if (match is not null) return match.Include;
            if (!options.Hidden && (entry.Name.StartsWith('.') || (entry.Attributes & FileAttributes.Hidden) != 0)) return false;
            if (_repository is null || _repository.Info.IsBare) return true;
            var path = Path.GetRelativePath(_repository.Info.WorkingDirectory, entry.Path);
            return !_repository.Ignore.IsPathIgnored(path.Replace(Path.DirectorySeparatorChar, '/'));
        }
    }
}
