using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// SIMH .tap unpacker.
//   default: parse PRIMOS MAGSAV format and recreate the directory tree
//   --raw:   write each tape file (between tape marks) as a single .dat blob
//
// MAGSAV reference: pdump.c by Jeff Lee (1985), https://github.com/arnoldrobbins/pdump

internal static class Program
{
    static int Main(string[] args)
    {
        bool raw = false;
        var pos = new List<string>();
        foreach (var a in args)
        {
            if (a is "--raw" or "-r") raw = true;
            else if (a is "--help" or "-h") { Usage(); return 0; }
            else pos.Add(a);
        }
        if (pos.Count is < 1 or > 2) { Usage(); return 1; }

        string tapePath = pos[0];
        string outDir = pos.Count == 2
            ? pos[1]
            : Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(tapePath)) ?? ".",
                Path.GetFileNameWithoutExtension(tapePath) + "_unpacked");
        Directory.CreateDirectory(outDir);

        return raw ? RawExtract(tapePath, outDir) : MagsavExtract(tapePath, outDir);
    }

    static void Usage()
    {
        Console.Error.WriteLine("Usage: SimhUnpack [--raw] <tape.tap> [output-dir]");
        Console.Error.WriteLine("  default  parse PRIMOS MAGSAV and recreate the directory tree");
        Console.Error.WriteLine("  --raw    dump each tape file (between tape marks) as one .dat blob");
    }

    // ---------------- SIMH .tap reader ----------------

    // Yields one item per record. null => tape mark.
    static IEnumerable<byte[]?> ReadSimhRecords(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        while (fs.Position + 4 <= fs.Length)
        {
            uint h = br.ReadUInt32();
            if (h == 0xFFFFFFFFu) yield break;          // end of medium
            if (h == 0xFFFFFFFEu) continue;             // erase gap
            if (h == 0u) { yield return null; continue; } // tape mark
            uint len = h & 0x00FFFFFFu;
            byte[] data = br.ReadBytes((int)len);
            if ((len & 1) != 0 && fs.Position < fs.Length) fs.Seek(1, SeekOrigin.Current);
            if (fs.Position + 4 <= fs.Length) br.ReadUInt32(); // trailer length, ignored
            yield return data;
        }
    }

    // ---------------- raw mode ----------------

    static int RawExtract(string tapePath, string outDir)
    {
        int fi = 0; FileStream? cur = null; int tm = 0;
        foreach (var rec in ReadSimhRecords(tapePath))
        {
            if (rec is null) { cur?.Dispose(); cur = null; if (++tm >= 2) break; continue; }
            tm = 0;
            cur ??= File.Create(Path.Combine(outDir, $"file{fi++:D4}.dat"));
            cur.Write(rec, 0, rec.Length);
        }
        cur?.Dispose();
        Console.WriteLine($"Done (raw). Wrote {fi} file(s) to {outDir}.");
        return 0;
    }

    // ---------------- MAGSAV (PRIMOS) extractor ----------------
    //
    // Every MAGSAV record begins with a 6-byte header (big-endian u16's):
    //   seqnum, length-in-words, rectyp
    // rectyp:  1 = data/password,  2 = treename (path entries),  5 = end-of-tape
    //
    // Treename record carries N entries of 48 bytes each:
    //   N = (length_in_words - 3) / 24
    // Each entry layout:
    //   off  size  field
    //    0    1    t_type
    //    1    1    t_unused1
    //    2   32    t_name        (parity-set ASCII, space-padded)
    //   34    2    t_prot
    //   36    2    t_aclprot
    //   38    1    t_unused2
    //   39    1    t_file        (0/1 = file, 4/5 = directory)
    //   40    2    t_date
    //   42    2    t_time
    //   44    4    t_unused3
    //
    // Path = each entry's name joined with '/'. The LAST entry's t_file decides type.
    // Directory treename → next record is a "password" data record (skipped).
    // File treename → following data records carry the file content until the next
    // treename or EOT.
    //
    // File data is parity-set 7-bit ASCII with run-length space compression:
    //   0x11 (^Q) followed by N => insert N spaces.
    // After a newline written at an even byte index, skip the next byte (word-pad).

    const int RecHdrBytes = 6;
    const int EntryBytes  = 48;

    static ushort BE16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);

    static int MagsavExtract(string tapePath, string outDir) =>
        new MagsavExtractor(outDir).Run(tapePath);

    sealed class MagsavExtractor
    {
        readonly string outDir;
        int state = 1;
        FileStream? curFile;
        bool dc1;
        int fileCount, dirCount;

        public MagsavExtractor(string outDir) { this.outDir = outDir; }

        public int Run(string tapePath)
        {
            foreach (var rec in ReadSimhRecords(tapePath))
            {
                if (state == 0) break;

                if (rec is null)
                {
                    if (state == 2) state = 3;       // EOF after volume header
                    else if (state == 6) state = 0;  // EOF after EOT — done
                    continue;
                }

                if (state == 1)
                {
                    int rev  = BE16(rec, 14);
                    int reel = BE16(rec, 16);
                    string date = StripParityField(rec, 8, 6);
                    string name = StripParityField(rec, 18, 6);
                    Console.WriteLine($"MAGSAV tape '{name}'  rev {rev}  reel {reel}  date {date}");
                    state = 2;
                    continue;
                }

                int rectyp = BE16(rec, 4);
                switch (state)
                {
                    case 3:
                        if (rectyp == 5) { state = 6; break; }
                        if (rectyp != 2) throw new InvalidDataException($"state 3: unexpected rectyp {rectyp}");
                        HandleTreename(rec);
                        break;

                    case 4:
                        if (rectyp != 1) throw new InvalidDataException($"state 4: expected password (1), got {rectyp}");
                        state = 3;
                        break;

                    case 5:
                        if (rectyp == 5) { Close(); state = 6; break; }
                        if (rectyp == 1) { WriteData(rec); break; }
                        if (rectyp == 2) { Close(); HandleTreename(rec); break; }
                        throw new InvalidDataException($"state 5: unexpected rectyp {rectyp}");

                    default:
                        throw new InvalidDataException($"unexpected state {state}");
                }
            }

            Close();
            Console.WriteLine($"Done. {fileCount} file(s), {dirCount} directory(ies) extracted to {outDir}.");
            return 0;
        }

        void Close()
        {
            curFile?.Dispose();
            curFile = null;
        }

        static int ParseTreename(byte[] rec, out string path)
        {
            int lenWords = BE16(rec, 2);
            int entries  = (lenWords - 3) / 24;
            var parts = new List<string>(entries);
            int tFile = 0;
            for (int e = 0; e < entries; e++)
            {
                int off = RecHdrBytes + e * EntryBytes;
                var sb = new StringBuilder(32);
                for (int k = 0; k < 32; k++)
                {
                    char c = (char)(rec[off + 2 + k] & 0x7F);
                    if (c <= ' ' || c == 0x7F) break; // space, NUL, or control = end of name
                    AppendNameChar(sb, char.ToLowerInvariant(c));
                }
                parts.Add(sb.Length == 0 ? "_" : sb.ToString());
                tFile = rec[off + 39];
            }
            path = string.Join('/', parts);
            return tFile;
        }

        void HandleTreename(byte[] rec)
        {
            int tFile = ParseTreename(rec, out var path);
            string full = Path.Combine(outDir, path);
            if (tFile is 0 or 1)
            {
                Close();
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                curFile = File.Create(full);
                dc1 = false;
                fileCount++;
                Console.WriteLine($"  file: {path}");
                state = 5;
            }
            else
            {
                if (tFile is 4 or 5)
                {
                    Directory.CreateDirectory(full);
                    dirCount++;
                    Console.WriteLine($"  dir:  {path}/");
                }
                state = 4;
            }
        }

        void WriteData(byte[] rec)
        {
            if (curFile is null) return;
            int dataBytes = (BE16(rec, 2) * 2) - RecHdrBytes;
            // Worst case (all chars + every other byte is a space-run-end): bound generously.
            var buf = new MemoryStream(dataBytes * 2);
            for (int i = 0; i < dataBytes; i++)
            {
                byte b = (byte)(rec[RecHdrBytes + i] & 0x7F);
                if (dc1)
                {
                    for (int k = 0; k < b; k++) buf.WriteByte((byte)' ');
                    dc1 = false;
                    continue;
                }
                if (b == 0x11) { dc1 = true; continue; }
                buf.WriteByte(b);
                if (b == (byte)'\n' && (i & 1) == 0) i++; // skip pad to keep next char on even offset
            }
            var arr = buf.GetBuffer();
            curFile.Write(arr, 0, (int)buf.Length);
        }
    }

    static string StripParityField(byte[] b, int o, int n)
    {
        var sb = new StringBuilder(n);
        for (int i = 0; i < n; i++)
        {
            char c = (char)(b[o + i] & 0x7F);
            if (c <= ' ' || c == 0x7F) break;
            AppendNameChar(sb, c);
        }
        return sb.ToString();
    }

    // PRIMOS allows filename chars that Windows forbids (e.g. '*', '?', '|').
    // Percent-encode any Windows-invalid char so the original name is recoverable.
    static void AppendNameChar(StringBuilder sb, char c)
    {
        if (c == '<' || c == '>' || c == ':' || c == '"' ||
            c == '/' || c == '\\' || c == '|' || c == '?' || c == '*')
            sb.Append('%').Append(((int)c).ToString("X2"));
        else
            sb.Append(c);
    }
}
