using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace MissionGunner.Voice
{
    /// <summary>
    /// Development check for the C# G2P: phonemizes every line of a text file (or, with --predict,
    /// runs g2p_en's GRU on every word) so voice/export/check_g2p.py can compare it with misaki.
    ///
    ///   G2pCheck.exe models input.txt output.txt [--british] [--no-fallback] [--predict]
    /// </summary>
    internal static class G2pCheck
    {
        private static int Main(string[] args)
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("usage: G2pCheck models input.txt output.txt [--british] [--no-fallback] [--predict]");
                return 2;
            }

            string models = args[0];
            bool british = args.Contains("--british");
            bool noFallback = args.Contains("--no-fallback");
            bool predict = args.Contains("--predict");

            var frontend = (IDictionary)new JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                .DeserializeObject(File.ReadAllText(Path.Combine(models, "frontend.json"), Encoding.UTF8));
            string[] graphemes = ((IEnumerable)frontend["g2p_graphemes"]).Cast<string>().ToArray();
            string[] phonemes = ((IEnumerable)frontend["g2p_phonemes"]).Cast<string>().ToArray();
            var gru = new G2pEn(Path.Combine(models, "g2p.bin"), graphemes, phonemes, british);

            var lines = File.ReadAllLines(args[1], Encoding.UTF8);
            var output = new string[lines.Length];
            var watch = System.Diagnostics.Stopwatch.StartNew();
            if (predict)
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    output[i] = string.Join(" ", gru.Predict(lines[i]));
                }
            }
            else
            {
                var lexicon = new Lexicon(models, british);
                Console.Error.WriteLine("lexicon loaded in " + watch.ElapsedMilliseconds + " ms");
                watch.Restart();
                var g2p = new EnglishG2P(lexicon, noFallback ? null : (Func<MToken, Reading>)gru.Read, noFallback ? "❓" : "");
                for (int i = 0; i < lines.Length; i++)
                {
                    output[i] = g2p.Phonemize(lines[i]);
                }
            }

            Console.Error.WriteLine(lines.Length + " lines in " + watch.ElapsedMilliseconds + " ms");
            File.WriteAllLines(args[2], output, new UTF8Encoding(false));
            return 0;
        }
    }
}
