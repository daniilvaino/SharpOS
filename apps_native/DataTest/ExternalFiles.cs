using System;
using System.Collections.Generic;
using System.Formats.Cbor;
using System.IO;
using System.Text;
using SharpOS.AppSdk;
using SharpOS.Std.Pipes;

namespace DataApps
{
    // Tests 16 and 17 (step206): a stream of objects kept in a file as it is
    // (externalpipe), and CBOR.
    internal static unsafe partial class AppEntry
    {
        // ---- 16 ----

        private static void ExternalPipeFiles()
        {
            // A class: > keeps it, READ gives the same type and the same values back.
            using (PipeWriter<Record> w = Pipe.To("WRITE t16.pipe").Write<Record>())
                for (int i = 0; i < 3; i++) w.Copy(MakeRecord(i));
            byte[] file = File.ReadAllBytes("t16.pipe");
            Check("16: the file starts with the signature", ExternalPipe.StartsWithSignature(file));

            int records = 0, others = 0;
            foreach (View v in Pipe.From("READ t16.pipe"))
            {
                if (v.TypeName == "DataApps.Record") records++;
                else others++;
            }
            Check("16: READ gives three DataApps.Record messages", records == 3 && others == 0);
            Check("16: equal field by field" + RecordsBack("READ t16.pipe", 3), RecordsBack("READ t16.pipe", 3) == "");

            // >> of the same type adds; of another is refused and changes nothing.
            using (PipeWriter<Record> w = Pipe.To("WRITE t16.pipe --append").Write<Record>())
                for (int i = 0; i < 2; i++) w.Copy(MakeRecord(i));
            Check("16: >> of the same type: five messages" + RecordsBack("READ t16.pipe", 5), RecordsBack("READ t16.pipe", 5) == "");
            int five = File.ReadAllBytes("t16.pipe").Length;
            int other = Sh("SAMPLE_PIPEGEN 2 >> t16.pipe");
            Check("16: >> of another type is refused (exit " + other.ToString() + ")", other == 1);
            Check("16: and the file is as it was", File.ReadAllBytes("t16.pipe").Length == five);

            // CONVERT --to externalpipe writes the same bytes; --from externalpipe reads them.
            Check("16: READ | CONVERT --to externalpipe > b", Sh("READ t16.pipe | CONVERT --to externalpipe > t16b.pipe") == 0);
            Check("16: the same bytes as the file", SameBytes(File.ReadAllBytes("t16.pipe"), File.ReadAllBytes("t16b.pipe")));
            Check("16: READ --bytes | CONVERT --from externalpipe" + RecordsBack("READ t16b.pipe --bytes | CONVERT --from externalpipe", 5),
                  RecordsBack("READ t16b.pipe --bytes | CONVERT --from externalpipe", 5) == "");

            // An Expando: JSON → Expando → file → Expando → JSON is the same text.
            Sh("SAMPLE_PIPEGEN 5 | CONVERT --to json > t16in.json");
            Check("16: Expando into a file", Sh("READ t16in.json | CONVERT --from json > t16x.pipe") == 0);
            Check("16: and out of it", Sh("READ t16x.pipe | CONVERT --to json > t16x.json") == 0);
            Check("16: the JSON is the same", Text("t16x.json") == Text("t16in.json"));

            // A query binds over the file's description, as over a live writer.
            Sh("SAMPLE_PIPEGEN 5 > t16g.pipe");
            int levels = 0, count = 0;
            foreach (View v in Pipe.From("READ t16g.pipe | KQL 'where Level > 2'"))
            {
                levels += (int)v["Level"];
                count++;
            }
            Check("16: READ | KQL 'where Level > 2': levels 3 and 4", count == 2 && levels == 7);

            // The writer's hints go into the file and come back with READ
            // (step239): `FETCH > f; READ f` showed the record it hides.
            Sh("FETCH > t16f.pipe");
            Check("16: FETCH > f keeps 'not for the terminal'", HintsIn("t16f.pipe") == PipeHints.NotForTerminal);
            Sh("READ t16f.pipe > t16f2.pipe");
            Check("16: READ f > g keeps it too", HintsIn("t16f2.pipe") == PipeHints.NotForTerminal);
            Check("16: a stream without hints has none", HintsIn("t16g.pipe") == PipeHints.None);

            // Console.IsOutputRedirected and its two siblings, as BCL code asks
            // them (step239): each end on its own.
            int toFile = Sh("DATATEST --child redirected > t16r.txt");
            int errToFile = Sh("DATATEST --child redirected 2> t16r.txt");
            int fromFile = Sh("DATATEST --child redirected < t16g.pipe");
            Check("16: > file: IsOutputRedirected (" + toFile.ToString() + ")", (toFile & 1) != 0);
            Check("16: 2> file: IsErrorRedirected (" + errToFile.ToString() + ")", (errToFile & 2) != 0);
            Check("16: < file: IsInputRedirected (" + fromFile.ToString() + ")", (fromFile & 4) != 0);
            Check("16: > file leaves the error stream the terminal (" + toFile.ToString() + ")", (toFile & 2) == 0);

            // Terminal text that does not reach the screen loses the
            // terminal's controls where it becomes plain text (step242);
            // a string of data keeps them.
            Sh("DATATEST --child coloured > t16c.txt");
            Check("16: Console > file: plain text (" + Text("t16c.txt").Replace("\u001b", "^[") + ")", Text("t16c.txt") == "red plain\n");
            Sh("DATATEST --child coloured 3> t16c3.txt");
            Check("16: stdtext 3> file: plain text", Text("t16c3.txt") == "bold\n");
            string lines = string.Join("|", Lines("DATATEST --child coloured | CONVERT --to lines"));
            Check("16: Console | CONVERT --to lines: plain (" + lines.Replace("\u001b", "^[") + ")", lines == "red plain");
            Sh("DATATEST --child coloured data > t16d.txt");
            Check("16: a string of data keeps its escapes", Text("t16d.txt") == "\u001b[31mred\u001b[0m\n");

            // A cut file: the whole messages, then a failure naming READ.
            byte[] whole = File.ReadAllBytes("t16.pipe");
            byte[] cut = new byte[whole.Length - 10];
            Array.Copy(whole, cut, cut.Length);
            File.WriteAllBytes("t16cut.pipe", cut);
            int got = 0;
            PipelineException failed = null;
            try { foreach (View v in Pipe.From("READ t16cut.pipe")) got++; }
            catch (PipelineException e) { failed = e; }
            Check("16: a cut file: four messages, then READ fails with 1 (" + got.ToString() + ")",
                  got == 4 && failed != null && failed.Stage == "READ" && failed.ExitCode == 1);

            // Strings and bytes stay what they are: no header, nothing added.
            Sh("SAMPLE_PIPEGEN 2 | CONVERT --to lines > t16s.txt");
            Check("16: a stream of strings is text", !ExternalPipe.StartsWithSignature(File.ReadAllBytes("t16s.txt"))
                  && Text("t16s.txt").StartsWith("PipeApps.LogEntry"));

            foreach (string f in new[] { "t16.pipe", "t16b.pipe", "t16x.pipe", "t16g.pipe", "t16cut.pipe", "t16f.pipe", "t16f2.pipe", "t16r.txt" })
                File.WriteAllBytes(f, new byte[0]);
        }

        // The hints in an externalpipe file's header; -1 when it has none to read.
        private static PipeHints HintsIn(string path)
        {
            byte[] bytes = File.Exists(path) ? File.ReadAllBytes(path) : new byte[0];
            int at = 0;
            var reader = new ExternalPipeReader(into =>
            {
                int n = Math.Min(into.Length, bytes.Length - at);
                new ReadOnlySpan<byte>(bytes, at, n).CopyTo(into);
                at += n;
                return n;
            });
            return reader.ReadHeader() ? reader.Hints : (PipeHints)(-1);
        }

        // "" when READ's records are the test's, numbered from 0 again after the first three; otherwise why not.
        private static string RecordsBack(string pipeline, int expected)
        {
            int n = 0;
            string differs = null;
            foreach (Record r in Pipe.From(pipeline).Into<Record>())
            {
                string d = Differs(MakeRecord(n < 3 ? n : n - 3), r);
                if (d != null && differs == null) differs = "record " + n.ToString() + ", " + d;
                n++;
            }
            if (n != expected) return " (" + n.ToString() + " records)";
            return differs == null ? "" : " (differs: " + differs + ")";
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        // ---- 18 (step207) ----

        // The files in apps_native/DataTest/esp, written by `DATATEST
        // --write-samples` on an earlier build and staged beside the apps:
        // every later build must read them as they were written. A change to
        // the block layout makes them refuse by its version, and they are
        // written again (Region.LayoutVersion).
        private const string SampleRecords = "sample-record.pipe", SampleExpandos = "sample-expando.pipe";

        // Where the build stages them: beside DATATEST (step207); written by --write-samples into the working directory.
        private const string SampleDirectory = "/tests/";

        private static int WriteSamples()
        {
            using (PipeWriter<Record> w = Pipe.To("WRITE " + SampleRecords).Write<Record>())
                for (int i = 0; i < 3; i++) w.Copy(MakeRecord(i));
            using (PipeWriter<Expando> w = Pipe.To("WRITE " + SampleExpandos).Write<Expando>())
                for (int i = 0; i < 3; i++) w.Copy(MakeExpando(i));
            Console.WriteLine("[datatest] samples written: " + SampleRecords + ", " + SampleExpandos);
            return 0;
        }

        // Every kind of value an Expando holds, nested ones too.
        private static Expando MakeExpando(int i)
        {
            var inner = new Expando();
            inner["name"] = "вложенный " + i.ToString();
            inner["weight"] = 0.5 * i;
            var e = new Expando();
            e["id"] = (long)i;
            e["small"] = i;
            e["big"] = ulong.MaxValue - (ulong)i;
            e["ratio"] = 1.0 / (i + 3);
            e["single"] = 1.5f * i;
            e["flag"] = i % 2 == 0;
            e["text"] = "строка № " + i.ToString();
            e["when"] = new DateTime(2026, 10, 13, 17, 0, i, DateTimeKind.Utc);
            e["span"] = new TimeSpan(TimeSpan.TicksPerHour + 2 * TimeSpan.TicksPerMinute + 3 * TimeSpan.TicksPerSecond + i);
            e["key"] = Guid.Parse("fedcba98-7654-3210-fedc-ba987654321" + i.ToString("x"));
            e["bytes"] = new byte[] { 0, 1, 2, (byte)i, 255 };
            e["list"] = new object[] { 1L, "два", 3.0, null };
            e["inner"] = inner;
            e["nothing"] = null;
            if (i == 2) e.Remove("small");
            return e;
        }

        private static void SampleFiles()
        {
            string records = SampleDirectory + SampleRecords, expandos = SampleDirectory + SampleExpandos;
            Check("18: " + SampleRecords + ": the records" + RecordsBack("READ " + records, 3),
                  RecordsBack("READ " + records, 3) == "");

            // The Expandos: what the sample gives is what the same Expandos made now give.
            using (PipeWriter<Expando> w = Pipe.To("CONVERT --to jsonl | WRITE t18now.json").Write<Expando>())
                for (int i = 0; i < 3; i++) w.Copy(MakeExpando(i));
            bool read = Sh("READ " + expandos + " | CONVERT --to jsonl > t18old.json") == 0;
            string now = Text("t18now.json"), old = read ? Text("t18old.json") : "";
            Check("18: " + SampleExpandos + ": the same values as now", read && now.Length > 0 && now == old);
            if (now != old) Console.WriteLine(old);

            // A damaged byte in a block; a layout of another number.
            byte[] damaged = File.ReadAllBytes(records);
            damaged[damaged.Length - 20] ^= 0x40;
            File.WriteAllBytes("t18bad.pipe", damaged);
            Check("18: a damaged block: READ fails with 1", FailsIn("READ t18bad.pipe", "READ", 1));
            byte[] other = File.ReadAllBytes(records);
            other[ExternalPipe.Signature.Length + 4] ^= 0x7F;
            File.WriteAllBytes("t18bad.pipe", other);
            Check("18: another layout version: READ fails with 1", FailsIn("READ t18bad.pipe", "READ", 1));
            File.WriteAllBytes("t18bad.pipe", new byte[0]);
        }

        // ---- 17 ----

        private static void CborRoundTrip()
        {
            // A class through CBOR and back by name.
            using (PipeWriter<Record> w = Pipe.To("CONVERT --to cbor | WRITE t17.cbor").Write<Record>())
                for (int i = 0; i < 3; i++) w.Copy(MakeRecord(i));
            byte[] doc = File.ReadAllBytes("t17.cbor");
            Check("17: --to cbor: the self-described tag, an array, the break",
                  doc.Length > 5 && doc[0] == 0xD9 && doc[1] == 0xD9 && doc[2] == 0xF7 && doc[3] == 0x9F && doc[doc.Length - 1] == 0xFF);
            Check("17: --from cbor | Into<Record>" + RecordsBack("READ t17.cbor | CONVERT --from cbor", 3),
                  RecordsBack("READ t17.cbor | CONVERT --from cbor", 3) == "");

            using (PipeWriter<Record> w = Pipe.To("CONVERT --to cborseq | WRITE t17s.cbor").Write<Record>())
                for (int i = 0; i < 3; i++) w.Copy(MakeRecord(i));
            Check("17: --to cborseq: a map first", (File.ReadAllBytes("t17s.cbor")[0] & 0xE0) == 0xA0);
            Check("17: --from cborseq" + RecordsBack("READ t17s.cbor | CONVERT --from cborseq", 3),
                  RecordsBack("READ t17s.cbor | CONVERT --from cborseq", 3) == "");
            Check("17: --from cbor takes a sequence too" + RecordsBack("READ t17s.cbor | CONVERT --from cbor", 3),
                  RecordsBack("READ t17s.cbor | CONVERT --from cbor", 3) == "");

            // Test 2's JSON through CBOR: the same values.
            File.WriteAllText("t17in.json", Tricky);
            Check("17: JSON → CBOR → JSON",
                  Sh("READ t17in.json | CONVERT --from json | CONVERT --to cbor | CONVERT --from cbor | CONVERT --to json > t17out.json") == 0);
            string differ = JsonValues.Differ(JsonValues.ParseAll(Encoding.UTF8.GetBytes(Tricky)),
                                              JsonValues.ParseAll(File.ReadAllBytes("t17out.json")), "$");
            Check("17: the values are the same" + (differ != null ? " (" + differ + ")" : ""), differ == null);

            // Written elsewhere: a definite array, tags 1 and 37, a byte string, a number as a key, a half.
            var cbor = new CborWriter(CborConformanceMode.Lax);
            cbor.WriteStartArray(2);
            cbor.WriteStartMap(3);
            cbor.WriteTextString("t");
            cbor.WriteTag(CborTag.UnixTimeSeconds);
            cbor.WriteInt64(1700000000);
            cbor.WriteTextString("u");
            cbor.WriteTag((CborTag)37);
            cbor.WriteByteString(new byte[] { 0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF, 0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF });
            cbor.WriteTextString("b");
            cbor.WriteByteString(new byte[] { 1, 2, 3 });
            cbor.WriteEndMap();
            cbor.WriteStartMap(2);
            cbor.WriteInt64(1);
            cbor.WriteTextString("one");
            cbor.WriteTextString("h");
            cbor.WriteTextString("HALF");
            cbor.WriteEndMap();
            cbor.WriteEndArray();
            byte[] made = cbor.Encode();
            // The text "HALF" (64 48 41 4C 46) becomes the half 1.5 (F9 3E 00) and two spare bytes dropped.
            byte[] bytes = Half(made);
            File.WriteAllBytes("t17d.cbor", bytes);
            List<string> json = Lines("READ t17d.cbor | CONVERT --from cbor | CONVERT --to jsonl");
            string expected = "{\"t\":\"2023-11-14T22:13:20.0000000Z\",\"u\":\"01234567-89ab-cdef-0123-456789abcdef\",\"b\":\"AQID\"}\n"
                              + "{\"1\":\"one\",\"h\":1.5}\n";
            Check("17: tags, bytes, a number key, a half", Join(json) == expected);
            if (Join(json) != expected) Console.WriteLine(Join(json));

            // Errors: an element that is not a map; an array without its break.
            File.WriteAllBytes("t17e1.cbor", new byte[] { 0x82, 0xA0, 0x01 });
            File.WriteAllBytes("t17e2.cbor", new byte[] { 0x9F, 0xA1, 0x61, 0x61, 0x01 });
            Check("17: an element that is not a map: CONVERT fails with 1", FailsIn("READ t17e1.cbor | CONVERT --from cbor", "CONVERT", 1));
            Check("17: an array cut before its break: CONVERT fails with 1", FailsIn("READ t17e2.cbor | CONVERT --from cbor", "CONVERT", 1));

            // Nesting past the reader's maximum depth (64): refused, not followed.
            byte[] deep = new byte[70];
            for (int i = 0; i < 69; i++) deep[i] = 0x81;
            deep[69] = 0x00;
            var deepReader = new CborReader(deep);
            int reached = 0;
            bool refused = false;
            try
            {
                while (true) { deepReader.ReadStartArray(); reached++; }
            }
            catch (CborContentException)
            {
                refused = true;
            }
            Check("17: nesting deeper than 64: refused at 65 (reached " + reached + ")", refused && reached == 64);
        }

        private static byte[] Half(byte[] made)
        {
            for (int i = 0; i + 5 <= made.Length; i++)
            {
                if (made[i] != 0x64 || made[i + 1] != (byte)'H' || made[i + 2] != (byte)'A' || made[i + 3] != (byte)'L' || made[i + 4] != (byte)'F')
                    continue;
                var result = new byte[made.Length - 2];
                Array.Copy(made, result, i);
                result[i] = 0xF9;
                result[i + 1] = 0x3E;
                result[i + 2] = 0x00;
                Array.Copy(made, i + 5, result, i + 3, made.Length - i - 5);
                return result;
            }
            return made;
        }

        private static bool FailsIn(string pipeline, string stage, int code)
        {
            try { foreach (View v in Pipe.From(pipeline)) { } }
            catch (PipelineException e) { return e.Stage == stage && e.ExitCode == code; }
            return false;
        }
    }
}
