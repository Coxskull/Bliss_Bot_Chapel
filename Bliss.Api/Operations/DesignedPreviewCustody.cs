using System.Security.Cryptography;

namespace Bliss.Api.Operations;

// Fixed synthetic artifact only. No user-selected path, customer data, or approval mutation.
public static class DesignedPreviewCustody
{
    public const string PreviewSha256="46505cfd59e6a9a8cc0f09388196bfcb91e6e7fb44240a20987cafd359d2a3a4";
    public const int ByteCount=88810;
    private const string Root="/data/designed-previews";
    private static readonly string Target=Path.Combine(Root,"alpha-designed-fictional-"+PreviewSha256+".mp4");
    public static bool Enabled => Environment.GetEnvironmentVariable("BLISS_DESIGNED_PREVIEW_CUSTODY")=="YES";
    public static bool Valid(byte[] bytes) => bytes.Length==ByteCount && bytes.AsSpan(4,4).SequenceEqual("ftyp"u8)
        && Convert.ToHexString(SHA256.HashData(bytes)).Equals(PreviewSha256,StringComparison.OrdinalIgnoreCase);
    private static bool SafeRoot() => Directory.Exists(Root)
        && (File.GetAttributes("/data")&FileAttributes.ReparsePoint)==0
        && (File.GetAttributes(Root)&FileAttributes.ReparsePoint)==0;
    public static async Task<byte[]?> Read(CancellationToken ct)
    {
        if(!Enabled)return null;
        try
        {
            if(!SafeRoot()||!File.Exists(Target)||(File.GetAttributes(Target)&FileAttributes.ReparsePoint)!=0)return null;
            await using var stream=new FileStream(Target,FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.Asynchronous);
            if(stream.Length!=ByteCount)return null;
            var bytes=new byte[ByteCount];
            await stream.ReadExactlyAsync(bytes,ct);
            return stream.ReadByte()==-1 && Valid(bytes)?bytes:null;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){return null;}
    }
    public static async Task<bool> Store(byte[] bytes,CancellationToken ct)
    {
        if(!Enabled||!Valid(bytes)||!OperatingSystem.IsLinux())return false;
        string? temp=null;
        try
        {
            if(!SafeRoot()){Console.Error.WriteLine("BLISS_DESIGNED_PREVIEW_CUSTODY_DIRECTORY_UNAVAILABLE");return false;}
            if(File.Exists(Target))return await Read(ct) is not null;
            temp=Path.Combine(Root,".alpha-designed-"+Guid.NewGuid().ToString("N")+".tmp");
            await using(var stream=new FileStream(temp,new FileStreamOptions{
                Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,Options=FileOptions.Asynchronous,
                UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite}))
            {
                await stream.WriteAsync(bytes,ct);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk:true);
            }
            try{File.Move(temp,Target,overwrite:false);}
            catch(IOException){if(!File.Exists(Target))return false;}
            return await Read(ct) is not null;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){Console.Error.WriteLine("BLISS_DESIGNED_PREVIEW_CUSTODY_WRITE_REFUSED "+e.GetType().Name);return false;}
        finally{if(temp is not null)try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
}
