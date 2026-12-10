# Shared reader for Visual Studio dynamic coverage XML (dotnet-coverage merge --output-format xml).
# One XmlReader pass builds a filename index. Callers must not SelectNodes the DOM per file:
# an 80MB+ report makes that scan take longer than the coverage job timeout.
# Dot-source this file. It has no side effects until a function runs.

Set-StrictMode -Version 2.0

function Initialize-CoverageType {
    if ('Twp.TestHygiene.CoverageIndex' -as [type]) { return }

    $code = @'
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace Twp.TestHygiene
{
    public sealed class CoverageFileStat
    {
        public string Path { get; set; }
        public int Covered { get; set; }
        public int Total { get; set; }
        public int Uncovered { get; set; }
        public string[] Spans { get; set; }
    }

    public sealed class CoverageFile
    {
        private readonly List<int> knownS = new List<int>();
        private readonly List<int> knownE = new List<int>();
        private readonly List<int> covS = new List<int>();
        private readonly List<int> covE = new List<int>();
        private bool normalized;

        public CoverageFile(string key, string displayPath)
        {
            this.Key = key;
            this.DisplayPath = displayPath;
        }

        public string Key { get; private set; }
        public string DisplayPath { get; private set; }
        public int RawRanges { get; private set; }
        public int KnownLines { get; private set; }
        public int CoveredLines { get; private set; }

        public void Prefer(string candidate)
        {
            if (candidate == null || candidate.Length == 0) return;
            bool candidateProduct = IsProduct(candidate);
            bool existingProduct = IsProduct(this.DisplayPath);
            if (existingProduct && !candidateProduct) return;
            if (!existingProduct && candidateProduct)
            {
                this.DisplayPath = candidate;
                return;
            }
            if (candidate.Length > this.DisplayPath.Length) this.DisplayPath = candidate;
        }

        public void Add(int start, int end, bool hit)
        {
            this.normalized = false;
            this.RawRanges++;
            this.knownS.Add(start);
            this.knownE.Add(end);
            if (hit)
            {
                this.covS.Add(start);
                this.covE.Add(end);
            }
        }

        public void Ensure()
        {
            if (this.normalized) return;
            Merge(this.knownS, this.knownE);
            Merge(this.covS, this.covE);
            this.KnownLines = Count(this.knownS, this.knownE);
            this.CoveredLines = Count(this.covS, this.covE);
            this.normalized = true;
        }

        public bool IsKnown(int line)
        {
            this.Ensure();
            return Contains(this.knownS, this.knownE, line);
        }

        public bool IsCovered(int line)
        {
            this.Ensure();
            return Contains(this.covS, this.covE, line);
        }

        public string[] UncoveredSpans()
        {
            this.Ensure();
            var result = new List<string>();
            int ci = 0;
            for (int i = 0; i < this.knownS.Count; i++)
            {
                int start = this.knownS[i];
                int end = this.knownE[i];
                int position = start;
                while (ci < this.covS.Count && this.covE[ci] < position) ci++;
                int look = ci;
                while (look < this.covS.Count && this.covS[look] <= end)
                {
                    int cs = this.covS[look];
                    int ce = this.covE[look];
                    if (cs > position) AddSpan(result, position, Math.Min(end, cs - 1));
                    if (ce + 1 > position) position = ce + 1;
                    if (position > end) break;
                    look++;
                }
                if (position <= end) AddSpan(result, position, end);
                if (look > ci) ci = look;
            }
            return result.ToArray();
        }

        private static bool IsProduct(string path)
        {
            if (path.StartsWith("src/", StringComparison.OrdinalIgnoreCase)) return true;
            return path.IndexOf("/src/", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void AddSpan(List<string> result, int start, int end)
        {
            if (end < start) return;
            if (start == end) result.Add(start.ToString(CultureInfo.InvariantCulture));
            else result.Add(start.ToString(CultureInfo.InvariantCulture) + "-" + end.ToString(CultureInfo.InvariantCulture));
        }

        private static int Count(List<int> starts, List<int> ends)
        {
            int n = 0;
            for (int i = 0; i < starts.Count; i++) n += ends[i] - starts[i] + 1;
            return n;
        }

        private static bool Contains(List<int> starts, List<int> ends, int line)
        {
            int lo = 0;
            int hi = starts.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) / 2);
                if (line < starts[mid]) hi = mid - 1;
                else if (line > ends[mid]) lo = mid + 1;
                else return true;
            }
            return false;
        }

        private static void Merge(List<int> starts, List<int> ends)
        {
            int n = starts.Count;
            if (n <= 1) return;
            int[] order = new int[n];
            for (int i = 0; i < n; i++) order[i] = i;
            Array.Sort(order, delegate(int a, int b)
            {
                int c = starts[a].CompareTo(starts[b]);
                if (c != 0) return c;
                return ends[a].CompareTo(ends[b]);
            });
            var ns = new List<int>(n);
            var ne = new List<int>(n);
            int cs = starts[order[0]];
            int ce = ends[order[0]];
            for (int i = 1; i < n; i++)
            {
                int s = starts[order[i]];
                int e = ends[order[i]];
                if (s <= ce + 1)
                {
                    if (e > ce) ce = e;
                }
                else
                {
                    ns.Add(cs);
                    ne.Add(ce);
                    cs = s;
                    ce = e;
                }
            }
            ns.Add(cs);
            ne.Add(ce);
            starts.Clear();
            ends.Clear();
            starts.AddRange(ns);
            ends.AddRange(ne);
        }
    }

    public sealed class CoverageIndex
    {
        private readonly Dictionary<string, CoverageFile> byKey = new Dictionary<string, CoverageFile>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<CoverageFile>> byName = new Dictionary<string, List<CoverageFile>>(StringComparer.OrdinalIgnoreCase);

        public static CoverageIndex Load(string path)
        {
            var index = new CoverageIndex();
            var settings = new XmlReaderSettings();
            settings.DtdProcessing = DtdProcessing.Prohibit;
            settings.IgnoreComments = true;
            settings.IgnoreWhitespace = true;
            var ranges = new List<RangeBuf>(1024);
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            bool inModule = false;
            using (XmlReader reader = XmlReader.Create(path, settings))
            {
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.Element)
                    {
                        if (reader.LocalName == "module")
                        {
                            ranges.Clear();
                            ids.Clear();
                            inModule = !reader.IsEmptyElement;
                        }
                        else if (inModule && reader.LocalName == "range")
                        {
                            string sid = reader.GetAttribute("source_id");
                            string sl = reader.GetAttribute("start_line");
                            string el = reader.GetAttribute("end_line");
                            string cov = reader.GetAttribute("covered");
                            int start;
                            int end;
                            if (sid != null && sl != null && el != null
                                && int.TryParse(sl, NumberStyles.Integer, CultureInfo.InvariantCulture, out start)
                                && int.TryParse(el, NumberStyles.Integer, CultureInfo.InvariantCulture, out end)
                                && end >= start)
                            {
                                bool hit = cov == "yes" || cov == "true" || cov == "partial";
                                ranges.Add(new RangeBuf(sid, start, end, hit));
                            }
                        }
                        else if (inModule && reader.LocalName == "source_file")
                        {
                            string id = reader.GetAttribute("id");
                            string sourcePath = reader.GetAttribute("path");
                            if (id != null && id.Length > 0 && sourcePath != null && sourcePath.Length > 0 && !ids.ContainsKey(id))
                            {
                                ids.Add(id, sourcePath);
                            }
                        }
                    }
                    else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "module" && inModule)
                    {
                        index.Flush(ids, ranges);
                        inModule = false;
                        ranges.Clear();
                        ids.Clear();
                    }
                }
            }
            if (inModule) index.Flush(ids, ranges);
            return index;
        }

        public List<CoverageFile> Match(string repoPath)
        {
            var result = new List<CoverageFile>();
            if (repoPath == null) return result;
            string normalized = repoPath.Replace('\\', '/').Trim();
            while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized.Substring(2);
            normalized = normalized.TrimStart('/');
            string fileName = FileNameOf(normalized);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CoverageFile direct;
            if (this.byKey.TryGetValue(normalized, out direct))
            {
                if (seen.Add(direct.Key)) result.Add(direct);
            }
            List<CoverageFile> bucket;
            if (fileName.Length > 0 && this.byName.TryGetValue(fileName, out bucket))
            {
                for (int i = 0; i < bucket.Count; i++)
                {
                    CoverageFile file = bucket[i];
                    string p = file.DisplayPath;
                    if (p.EndsWith(normalized, StringComparison.OrdinalIgnoreCase)
                        || p.EndsWith("/" + normalized, StringComparison.OrdinalIgnoreCase)
                        || p.EndsWith("/" + fileName, StringComparison.OrdinalIgnoreCase)
                        || p.EndsWith("\\" + fileName, StringComparison.OrdinalIgnoreCase)
                        || p.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (seen.Add(file.Key)) result.Add(file);
                    }
                }
            }
            return result;
        }

        public List<CoverageFileStat> ListForReport(string needle)
        {
            var list = new List<CoverageFileStat>();
            foreach (KeyValuePair<string, CoverageFile> pair in this.byKey)
            {
                CoverageFile file = pair.Value;
                if (file.RawRanges <= 0) continue;
                if (!MatchNeedle(file.DisplayPath, needle)) continue;
                file.Ensure();
                var stat = new CoverageFileStat();
                stat.Path = file.DisplayPath;
                stat.Covered = file.CoveredLines;
                stat.Total = file.KnownLines;
                stat.Uncovered = file.KnownLines - file.CoveredLines;
                stat.Spans = file.UncoveredSpans();
                list.Add(stat);
            }
            return list;
        }

        public static int DedupeSourceFiles(string inputPath, string outputPath)
        {
            int dropped = 0;
            var readerSettings = new XmlReaderSettings();
            readerSettings.DtdProcessing = DtdProcessing.Prohibit;
            var writerSettings = new XmlWriterSettings();
            writerSettings.OmitXmlDeclaration = true;
            writerSettings.Indent = false;
            writerSettings.CloseOutput = true;
            writerSettings.Encoding = new UTF8Encoding(false);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool inModule = false;
            using (XmlReader reader = XmlReader.Create(inputPath, readerSettings))
            using (XmlWriter writer = XmlWriter.Create(outputPath, writerSettings))
            {
                while (reader.Read())
                {
                    switch (reader.NodeType)
                    {
                        case XmlNodeType.XmlDeclaration:
                            writer.WriteProcessingInstruction("xml", reader.Value);
                            break;
                        case XmlNodeType.Element:
                            if (reader.LocalName == "module")
                            {
                                seen.Clear();
                                inModule = !reader.IsEmptyElement;
                            }
                            if (inModule && reader.LocalName == "source_file")
                            {
                                string id = reader.GetAttribute("id");
                                if (id == null) id = string.Empty;
                                if (!seen.Add(id))
                                {
                                    dropped++;
                                    SkipCurrent(reader);
                                    break;
                                }
                            }
                            WriteStart(reader, writer);
                            break;
                        case XmlNodeType.EndElement:
                            if (reader.LocalName == "module") inModule = false;
                            writer.WriteEndElement();
                            break;
                        case XmlNodeType.Text:
                            writer.WriteString(reader.Value);
                            break;
                        case XmlNodeType.CDATA:
                            writer.WriteCData(reader.Value);
                            break;
                        case XmlNodeType.Whitespace:
                        case XmlNodeType.SignificantWhitespace:
                            writer.WriteWhitespace(reader.Value);
                            break;
                        case XmlNodeType.Comment:
                            writer.WriteComment(reader.Value);
                            break;
                        case XmlNodeType.ProcessingInstruction:
                            writer.WriteProcessingInstruction(reader.Name, reader.Value);
                            break;
                        default:
                            break;
                    }
                }
            }
            return dropped;
        }

        public static void WriteSynthetic(string path, int modules, int rangesPerModule)
        {
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                writer.WriteLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
                writer.WriteLine("<results><modules>");
                for (int m = 0; m < modules; m++)
                {
                    writer.Write("<module name=\"M");
                    writer.Write(m.ToString(CultureInfo.InvariantCulture));
                    writer.Write(".dll\"><functions><function id=\"1\" name=\"M\" type_name=\"\"><ranges>");
                    for (int r = 0; r < rangesPerModule; r++)
                    {
                        int line = r + 1;
                        writer.Write("<range source_id=\"1\" start_line=\"");
                        writer.Write(line.ToString(CultureInfo.InvariantCulture));
                        writer.Write("\" end_line=\"");
                        writer.Write(line.ToString(CultureInfo.InvariantCulture));
                        writer.Write("\" covered=\"");
                        writer.Write((r % 5 == 0) ? "no" : "yes");
                        writer.Write("\"/>");
                    }
                    writer.Write("</ranges></function></functions><source_files>");
                    writer.Write("<source_file id=\"1\" path=\"C:/repo/src/Comp/File");
                    writer.Write(m.ToString(CultureInfo.InvariantCulture));
                    writer.Write(".cs\"/>");
                    writer.Write("<source_file id=\"1\" path=\"C:/repo/src/Comp/File");
                    writer.Write(m.ToString(CultureInfo.InvariantCulture));
                    writer.Write(".cs\"/>");
                    writer.WriteLine("</source_files></module>");
                }
                writer.WriteLine("</modules></results>");
            }
        }

        private void Flush(Dictionary<string, string> ids, List<RangeBuf> ranges)
        {
            var byId = new Dictionary<string, CoverageFile>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> pair in ids)
            {
                CoverageFile file = this.GetOrAdd(pair.Value);
                if (!byId.ContainsKey(pair.Key)) byId.Add(pair.Key, file);
            }
            for (int i = 0; i < ranges.Count; i++)
            {
                RangeBuf range = ranges[i];
                CoverageFile file;
                if (!byId.TryGetValue(range.Id, out file)) continue;
                file.Add(range.Start, range.End, range.Hit);
            }
        }

        private CoverageFile GetOrAdd(string rawPath)
        {
            string display = rawPath.Replace('\\', '/');
            string key = Canonical(display);
            CoverageFile file;
            if (!this.byKey.TryGetValue(key, out file))
            {
                file = new CoverageFile(key, display);
                this.byKey.Add(key, file);
                string name = FileNameOf(display);
                List<CoverageFile> bucket;
                if (!this.byName.TryGetValue(name, out bucket))
                {
                    bucket = new List<CoverageFile>();
                    this.byName.Add(name, bucket);
                }
                bucket.Add(file);
            }
            else
            {
                file.Prefer(display);
            }
            return file;
        }

        private static bool MatchNeedle(string path, string needle)
        {
            if (needle == null || needle.Trim().Length == 0)
            {
                return path.StartsWith("src/", StringComparison.OrdinalIgnoreCase)
                    || path.IndexOf("/src/", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            needle = needle.Replace('\\', '/').Trim();
            string fileName = FileNameOf(needle);
            string pathFile = FileNameOf(path);
            return path.EndsWith(needle, StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/" + needle, StringComparison.OrdinalIgnoreCase)
                || pathFile.Equals(fileName, StringComparison.OrdinalIgnoreCase);
        }

        private static string Canonical(string displayPath)
        {
            string[] markers = new string[] { "/src/", "/tests/", "/benchmarks/", "/tools/", "/examples/" };
            int best = -1;
            for (int m = 0; m < markers.Length; m++)
            {
                int i = displayPath.LastIndexOf(markers[m], StringComparison.OrdinalIgnoreCase);
                if (i > best) best = i;
            }
            if (best >= 0) return displayPath.Substring(best + 1);
            if (displayPath.StartsWith("src/", StringComparison.OrdinalIgnoreCase)
                || displayPath.StartsWith("tests/", StringComparison.OrdinalIgnoreCase)
                || displayPath.StartsWith("benchmarks/", StringComparison.OrdinalIgnoreCase)
                || displayPath.StartsWith("tools/", StringComparison.OrdinalIgnoreCase)
                || displayPath.StartsWith("examples/", StringComparison.OrdinalIgnoreCase))
            {
                return displayPath;
            }
            return displayPath.TrimStart('/');
        }

        private static string FileNameOf(string path)
        {
            int slash = path.LastIndexOf('/');
            int bslash = path.LastIndexOf('\\');
            int cut = slash > bslash ? slash : bslash;
            if (cut >= 0 && cut + 1 < path.Length) return path.Substring(cut + 1);
            return path;
        }

        private static void WriteStart(XmlReader reader, XmlWriter writer)
        {
            writer.WriteStartElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
            if (reader.HasAttributes)
            {
                while (reader.MoveToNextAttribute())
                {
                    writer.WriteAttributeString(reader.Prefix, reader.LocalName, reader.NamespaceURI, reader.Value);
                }
                reader.MoveToElement();
            }
            if (reader.IsEmptyElement) writer.WriteEndElement();
        }

        private static void SkipCurrent(XmlReader reader)
        {
            if (reader.IsEmptyElement) return;
            int depth = 1;
            while (depth > 0 && reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement) depth++;
                else if (reader.NodeType == XmlNodeType.EndElement) depth--;
            }
        }

        private struct RangeBuf
        {
            public RangeBuf(string id, int start, int end, bool hit)
            {
                this.Id = id;
                this.Start = start;
                this.End = end;
                this.Hit = hit;
            }

            public string Id;
            public int Start;
            public int End;
            public bool Hit;
        }
    }
}
'@

    $compiled = $false
    try {
        Add-Type -TypeDefinition $code -ReferencedAssemblies @('System.Xml') -ErrorAction Stop
        $compiled = $true
    }
    catch {
        $compiled = $false
    }
    if (-not $compiled) {
        Add-Type -TypeDefinition $code -ErrorAction Stop
    }
}

function Get-PowerShellHost {
    # Self-tests re-enter this script. Windows PowerShell has no pwsh on a minimal
    # image, and Linux pwsh has no powershell.exe. A real host's process path is
    # pwsh or powershell. The dotnet tool shim reports the muxer (dotnet) instead,
    # so that case uses pwsh from PATH.
    $path = (Get-Process -Id $PID).Path
    $leaf = [System.IO.Path]::GetFileName($path)
    if ($leaf -match '^(pwsh|powershell)(\.exe)?$') {
        return $path
    }

    $command = Get-Command pwsh -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }

    $command = Get-Command powershell -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }

    if ($path) {
        return $path
    }

    throw 'No PowerShell host is available to re-enter this script.'
}

function Get-CoverageIndex([string]$Path) {
    Initialize-CoverageType
    return [Twp.TestHygiene.CoverageIndex]::Load($Path)
}

function Repair-DynamicCoverageFile([string]$Path) {
    Initialize-CoverageType
    if (-not (Test-Path -LiteralPath $Path)) {
        Write-Error "Coverage XML not found: $Path"
        return 1
    }
    $temp = "$Path.deduping"
    $dropped = [Twp.TestHygiene.CoverageIndex]::DedupeSourceFiles((Resolve-Path -LiteralPath $Path).Path, $temp)
    if ($dropped -gt 0) {
        Move-Item -LiteralPath $temp -Destination $Path -Force
        Write-Host "Dropped $dropped duplicate source_file ids from $Path"
    }
    else {
        Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue
        Write-Host "No duplicate source_file ids in $Path"
    }
    return 0
}
