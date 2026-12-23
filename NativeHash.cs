using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace StutterFix
{
    // 윈도우 내장 SHA-256. Mono 의 SHA256Managed 는 UnityPlayer.dll(약 30MB) 하나에 0.5초가 걸린다
    internal static class NativeHash
    {
        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)] private static extern int BCryptOpenAlgorithmProvider(out IntPtr algorithm, string id, string provider, uint flags);
        [DllImport("bcrypt.dll")] private static extern int BCryptCloseAlgorithmProvider(IntPtr algorithm, uint flags);
        [DllImport("bcrypt.dll")] private static extern int BCryptCreateHash(IntPtr algorithm, out IntPtr hash, IntPtr obj, int objSize, IntPtr secret, int secretSize, uint flags);
        [DllImport("bcrypt.dll")] private static extern int BCryptHashData(IntPtr hash, byte[] data, int size, uint flags);
        [DllImport("bcrypt.dll")] private static extern int BCryptFinishHash(IntPtr hash, byte[] output, int size, uint flags);
        [DllImport("bcrypt.dll")] private static extern int BCryptDestroyHash(IntPtr hash);

        // 소문자 16진수. 내장 함수를 못 쓰면 관리 코드로 같은 값을 구한다
        internal static string Sha256(Stream stream)
        {
            long start = stream.CanSeek ? stream.Position : 0; IntPtr algorithm = IntPtr.Zero, hash = IntPtr.Zero; var result = new byte[32];
            try
            {
                if (BCryptOpenAlgorithmProvider(out algorithm, "SHA256", null, 0) == 0 && BCryptCreateHash(algorithm, out hash, IntPtr.Zero, 0, IntPtr.Zero, 0, 0) == 0)
                {
                    var buffer = new byte[1 << 20]; bool ok = true; int n;
                    while ((n = stream.Read(buffer, 0, buffer.Length)) > 0) if (BCryptHashData(hash, buffer, n, 0) != 0) { ok = false; break; }
                    if (ok && BCryptFinishHash(hash, result, 32, 0) == 0) return Hex(result);
                }
            }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }
            finally
            {
                if (hash != IntPtr.Zero) BCryptDestroyHash(hash);
                if (algorithm != IntPtr.Zero) BCryptCloseAlgorithmProvider(algorithm, 0);
            }
            stream.Position = start;
            using (var sha = System.Security.Cryptography.SHA256.Create()) return Hex(sha.ComputeHash(stream));
        }

        private static string Hex(byte[] b) { var s = new StringBuilder(64); foreach (var x in b) s.Append(x.ToString("x2")); return s.ToString(); }
    }
}
