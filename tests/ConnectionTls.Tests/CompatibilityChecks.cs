using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using UCS.Logic.Manager;
using UCS.Utilities.TweetNaCl;
using UCS.Utilities.ZLib;

internal static class CompatibilityChecks
{
    private static byte[] Hex(string text) => Enumerable.Range(0, text.Length / 2)
        .Select(i => Convert.ToByte(text.Substring(i * 2, 2), 16)).ToArray();

    internal static void Run(Action<bool, string> check)
    {
        // Independent published vectors protect the logical-shift replacements.
        // https://www.rfc-editor.org/rfc/rfc7748#section-6.1
        byte[] alice = Hex("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
        byte[] publicKey = new byte[32];
        curve25519.crypto_scalarmult_base(publicKey, alice);
        check(publicKey.SequenceEqual(Hex("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a")), "RFC 7748 public key");
        byte[] shared = new byte[32];
        curve25519.crypto_scalarmult(shared, alice, Hex("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f"));
        check(shared.SequenceEqual(Hex("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742")), "RFC 7748 shared secret");

        // https://www.rfc-editor.org/rfc/rfc8439#section-2.5.2
        byte[] key = Hex("85d6be7857556d337f4452fe42d506a80103808afb0db2fd4abff6af4149f51b");
        byte[] message = Encoding.ASCII.GetBytes("Cryptographic Forum Research Group");
        byte[] tag = new byte[16];
        poly1305.crypto_onetimeauth(tag, 0, message, 0, message.Length, key);
        check(tag.SequenceEqual(Hex("a8061dc1305136c6c22b8baf0c0127a9")), "RFC 8439 Poly1305 tag");
        check(poly1305.crypto_onetimeauth_verify(tag, 0, message, 0, message.Length, key) == 0, "valid Poly1305 tag accepted");
        tag[0] ^= 128;
        check(poly1305.crypto_onetimeauth_verify(tag, 0, message, 0, message.Length, key) == -1, "changed Poly1305 tag rejected");

        // libsodium test/default/core1, core2, and stream2 published vectors.
        // https://github.com/jedisct1/libsodium/tree/master/test/default
        byte[] constant = Encoding.ASCII.GetBytes("expand 32-byte k");
        byte[] first = new byte[32];
        hsalsa20.crypto_core(first, new byte[16], shared, constant);
        check(first.SequenceEqual(Hex("1b27556473e985d462cd51197a9a46c76009549eac6474f206c4ee0844f68389")), "libsodium HSalsa20 first key");
        byte[] second = new byte[32];
        hsalsa20.crypto_core(second, Hex("69696ee955b62b73cd62bda875fc73d6"), first, constant);
        check(second.SequenceEqual(Hex("dc908dda0b9344a953629b733820778880f3ceb421bb61b91cbd4c3e66256ce4")), "libsodium HSalsa20 second key");
        byte[] stream = new byte[4194304];
        salsa20.crypto_stream_xor(stream, new byte[stream.Length], stream.Length, Hex("8219e0036b7a0b37"), 0, second);
        using (var hash = SHA256.Create())
            check(hash.ComputeHash(stream).SequenceEqual(Hex("662b9d0e3463029156069b12f918691a98f7dfb2ca0393c96bbfc6b1fbd630a2")), "libsodium Salsa20 stream with counter carry");

        // Decode a fixture made by Python zlib, and decode our compressed
        // output with the framework's independent DEFLATE implementation.
        byte[] bytes = Enumerable.Range(0, 8192).Select(i => (byte)i).ToArray();
        byte[] fixture = Convert.FromBase64String("eJxjYGRiZmFlY+fg5OLm4eXjFxAUEhYRFROXkJSSlpGVk1dQVFJWUVVT19DU0tbR1dM3MDQyNjE1M7ewtLK2sbWzd3B0cnZxdXP38PTy9vH18w8IDAoOCQ0Lj4iMio6JjYtPSExKTklNS8/IzMrOyc3LLygsKi4pLSuvqKyqrqmtq29obGpuaW1r7+js6u7p7eufMHHS5ClTp02fMXPW7Dlz581fsHDR4iVLly1fsXLV6jVr163fsHHT5i1bt23fsXPX7j179+0/cPDQ4SNHjx0/cfLU6TNnz52/cPHS5StXr12/cfPW7Tt3791/8PDR4ydPnz1/8fLV6zdv373/8PHT5y9fv33/8fPX7z9///1nGPX/qP9H/T/q/1H/j/p/1P+j/h/1/6j/R/0/6v9R/4/6f9T/o/4f9f+o/0f9P+r/Uf+P+n/U/6P+H/X/qP9H/T/q/1H/j/p/GPgfADpU8OI=");
        check(ZlibStream.UncompressBuffer(fixture).SequenceEqual(bytes), "decode independent zlib fixture");
        byte[] compressed = ZlibStream.CompressBuffer(bytes);
        using (var input = new MemoryStream(compressed, 2, compressed.Length - 6))
        using (var inflater = new System.IO.Compression.DeflateStream(input, System.IO.Compression.CompressionMode.Decompress))
        using (var output = new MemoryStream())
        {
            inflater.CopyTo(output);
            check(output.ToArray().SequenceEqual(bytes), "framework decodes production compression");
        }

#if NETCOREAPP3_1
        // Exercise the real base editor's worksheet selection with the Core
        // dependency, including the first sheet and Unicode cell contents.
        string path = Path.Combine(Path.GetTempPath(), "hbs-workbook-" + Guid.NewGuid() + ".xlsx");
        try
        {
            using (var workbook = new OfficeOpenXml.ExcelPackage())
            {
                workbook.Workbook.Worksheets.Add("First").Cells[1, 1].Value = "Cannon_炮";
                workbook.Workbook.Worksheets.Add("Second").Cells[1, 1].Value = "HQ";
                workbook.SaveAs(new FileInfo(path));
            }
            MethodInfo read = typeof(BaseEditorManager).GetMethod("ReadExcel", BindingFlags.Static | BindingFlags.NonPublic);
            var firstSheet = (string[,])read.Invoke(null, new object[] { path, 0 });
            var secondSheet = (string[,])read.Invoke(null, new object[] { path, 1 });
            check(firstSheet[0, 0] == "Cannon_炮", "base editor reads first worksheet and Unicode");
            check(secondSheet[0, 0] == "HQ", "base editor reads next worksheet");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
#endif
    }
}
