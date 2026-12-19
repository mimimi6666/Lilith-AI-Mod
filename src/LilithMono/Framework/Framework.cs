using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

internal static class MonoCompatibility
{
    [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();
    internal static int ProcessId => unchecked((int)GetCurrentProcessId());
    internal static long TickCount64 => unchecked((long)GetTickCount64());
    [ThreadStatic] private static Random? _random;
    internal static Random ThreadRandom => _random ??= new Random(BitConverter.ToInt32(RandomBytes(4),0));
    internal static byte[] RandomBytes(int length)
    {
        byte[] result = new byte[length];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(result);
        return result;
    }
    internal static string ToHexString(ReadOnlySpan<byte> data)
    {
        const string digits="0123456789ABCDEF";
        var result = new char[checked(data.Length*2)];
        for(int i=0; i<data.Length; i++)
        {
            result[i*2]=digits[data[i]>>4];
            result[i*2+1]=digits[data[i]&15];
        }
        return new string(result);
    }
    private static int Nibble(char c) => c switch
    {
        >= '0' and <= '9' => c-'0',
        >= 'A' and <= 'F' => c-'A'+10,
        >= 'a' and <= 'f' => c-'a'+10,
        _ => throw new FormatException("Invalid hexadecimal digit.")
    };
    internal static byte[] FromHexString(string value)
    {
        if(value==null) throw new ArgumentNullException(nameof(value));
        if((value.Length&1)!=0) throw new FormatException("Incomplete hexadecimal byte.");
        byte[] bytes=new byte[value.Length/2];
        for(int i=0;i<bytes.Length;i++) bytes[i]=(byte)((Nibble(value[2*i])<<4)|Nibble(value[2*i+1]));
        return bytes;
    }
    internal static byte[] HashData(byte[] data)
    {
        using var hash=SHA256.Create();
        return hash.ComputeHash(data);
    }
    internal static byte[] HashData(Stream data)
    {
        using var hash=SHA256.Create();
        return hash.ComputeHash(data);
    }
    internal static byte[] HashData(ReadOnlySpan<byte> data) => HashData(data.ToArray());
    internal static T[] GetValues<T>() where T:struct, Enum => (T[])Enum.GetValues(typeof(T));
    internal static bool IsDefined<T>(T value) where T:struct, Enum => Enum.IsDefined(typeof(T),value);
    internal static ValueTask<T> FromResult<T>(T item) => new ValueTask<T>(item);
    internal static string Create(IFormatProvider culture,FormattableString text) => text.ToString(culture);
    internal static string TrimEndingDirectorySeparator(string path)
    {
        if(path.Length > Path.GetPathRoot(path).Length && (path.EndsWith("\\",StringComparison.Ordinal) || path.EndsWith("/",StringComparison.Ordinal)))
            return path.Substring(0,path.Length-1);
        return path;
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    private static extern bool MoveFileExW(string source,string destination,uint flags);
    // Do not introduce a delete/recreate window in configuration transactions.
    internal static void Move(string source,string destination,bool overwrite=false)
    {
        if(!overwrite) { File.Move(source,destination); return; }
        if (!MoveFileExW(Path.GetFullPath(source), Path.GetFullPath(destination), 1|2))
        {
            int error=Marshal.GetLastWin32Error();
            if(error==5) throw new UnauthorizedAccessException();
            throw new IOException("File replacement failed.",new Win32Exception(error));
        }
    }

    public static Task WaitAsync(this Task task,CancellationToken token) => task.WaitAsync(Timeout.InfiniteTimeSpan,token);
    public static Task<T> WaitAsync<T>(this Task<T> task,CancellationToken token) => task.WaitAsync(Timeout.InfiniteTimeSpan,token);
    public static async Task<T> WaitAsync<T>(this Task<T> task,TimeSpan timeout,CancellationToken token)
    {
        await WaitAsync((Task)task,timeout,token).ConfigureAwait(false);
        return await task.ConfigureAwait(false);
    }
    public static async Task WaitAsync(this Task task,TimeSpan timeout,CancellationToken token)
    {
        if(!task.IsCompleted)
        {
            using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
            var delay=Task.Delay(timeout,lifetime.Token);
            var first=await Task.WhenAny(task,delay).ConfigureAwait(false);
            lifetime.Cancel();
            if(first!=task)
            {
                token.ThrowIfCancellationRequested();
                throw new TimeoutException();
            }
        }
        await task.ConfigureAwait(false);
    }
    public static Task<Stream> ReadAsStreamAsync(this HttpContent body,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return body.ReadAsStreamAsync().WaitAsync(token);
    }
    public static async Task ConnectAsync(this System.Net.Sockets.TcpClient client,string host,int port,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stop=token.Register(client.Close);
        try { await client.ConnectAsync(host,port).WaitAsync(token).ConfigureAwait(false); }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }
    public static Task<string> ReadAsStringAsync(this HttpContent body,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return body.ReadAsStringAsync().WaitAsync(token);
    }
    public static IEnumerable<MonoScalar> EnumerateRunes(this string s)
    {
        for (int i=0; i<s.Length; i++)
        {
            if(!char.IsSurrogate(s[i])) yield return new MonoScalar(s[i]);
            else if(char.IsSurrogatePair(s,i)) yield return MonoScalar.GetRuneAt(s,i++);
            else yield return new MonoScalar(0xfffd);
        }
    }
}

internal readonly struct MonoScalar
{
    public int Value {get;}
    internal MonoScalar(int value) => Value=value;
    public override string ToString() => char.ConvertFromUtf32(Value);
    public static MonoScalar GetRuneAt(string s,int i) => new MonoScalar(char.ConvertToUtf32(s,i));
    public static UnicodeCategory GetUnicodeCategory(MonoScalar scalar) => CharUnicodeInfo.GetUnicodeCategory(scalar.ToString(),0);
    public static bool IsWhiteSpace(MonoScalar scalar) => scalar.Value<=char.MaxValue && char.IsWhiteSpace((char)scalar.Value);
}
