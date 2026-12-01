using System.Security.Cryptography;
using System.Text;

namespace Bliss.Api.Operations;

// Private persistent copies only, outside the public web root. Never accept a
// caller-provided path or filename. The caller must verify the current order,
// manifest, membership and signed reconciliation in its own transaction.
public static class StarterPackageFileCustody
{
    public const int MaxBytes=8*1024*1024;
    public static bool Enabled=>Environment.GetEnvironmentVariable("BLISS_STARTER_PACKAGE_FILE_CUSTODY")=="YES";
    private const string Root="/data/starter-package-files";
    public static string? MediaType(string id)=>id switch{
        "static_or_carousel_creative_1" or "static_or_carousel_creative_2"=>"image/png",
        "short_vertical_or_social_video"=>"video/mp4",
        "advertising_copy_set_1" or "advertising_copy_set_2" or "advertising_copy_set_3"=>"text/plain",
        _=>null
    };
    public static string? Extension(string id)=>MediaType(id) switch{"image/png"=>".png","video/mp4"=>".mp4","text/plain"=>".txt",_=>null};
    public static bool Valid(string id,string hash,byte[] bytes)
    {
        if(bytes.Length<1||bytes.Length>MaxBytes||hash.Length!=64
            ||!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),hash,StringComparison.Ordinal))return false;
        switch(MediaType(id)){
            case "image/png":return bytes.Length>=24&&bytes.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10});
            case "video/mp4":return bytes.Length>=12&&bytes.AsSpan(4,4).SequenceEqual("ftyp"u8);
            case "text/plain":
                if(bytes.Length>128*1024)return false;
                try{return !string.IsNullOrWhiteSpace(new UTF8Encoding(false,true).GetString(bytes))&&
                    !new UTF8Encoding(false,true).GetString(bytes).Any(c=>char.IsControl(c)&&c is not ('\r' or '\n' or '\t'));}
                catch(DecoderFallbackException){return false;}
            default:return false;
        }
    }
    private static bool SafeDirectory(string path)=>Directory.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)==0;
    private static string? PathFor(Guid offerId,Guid evidenceId,string id,bool create)
    {
        if(!Enabled||!OperatingSystem.IsLinux()||offerId==Guid.Empty||evidenceId==Guid.Empty||Extension(id) is not string ext||!SafeDirectory("/data"))return null;
        if(create)Directory.CreateDirectory(Root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        if(!SafeDirectory(Root))return null;
        var order=Path.Combine(Root,offerId.ToString("N"));
        if(create)Directory.CreateDirectory(order,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        if(!SafeDirectory(order))return null;
        var evidence=Path.Combine(order,evidenceId.ToString("N"));
        if(create)Directory.CreateDirectory(evidence,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        return SafeDirectory(evidence)?Path.Combine(evidence,id+ext):null;
    }
    public static async Task<byte[]?> Read(Guid offerId,Guid evidenceId,string id,string hash,CancellationToken ct)
    {
        try{
            var path=PathFor(offerId,evidenceId,id,false);
            if(path is null||!File.Exists(path)||(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return null;
            await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.Asynchronous);
            if(stream.Length<1||stream.Length>MaxBytes)return null;
            var bytes=new byte[(int)stream.Length];await stream.ReadExactlyAsync(bytes,ct);
            return stream.ReadByte()==-1&&Valid(id,hash,bytes)?bytes:null;
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){return null;}
    }
    public static async Task<bool> Store(Guid offerId,Guid evidenceId,string id,string hash,byte[] bytes,CancellationToken ct)
    {
        if(!Valid(id,hash,bytes))return false;
        string? temp=null;
        try{
            var target=PathFor(offerId,evidenceId,id,true);if(target is null)return false;
            if(File.Exists(target))return await Read(offerId,evidenceId,id,hash,ct) is not null;
            temp=Path.Combine(Path.GetDirectoryName(target)!,"."+Guid.NewGuid().ToString("N")+".tmp");
            await using(var stream=new FileStream(temp,new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write,
                Share=FileShare.None,Options=FileOptions.Asynchronous,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite})){
                await stream.WriteAsync(bytes,ct);await stream.FlushAsync(ct);stream.Flush(true);
            }
            try{File.Move(temp,target,overwrite:false);}catch(IOException){if(!File.Exists(target))return false;}
            return await Read(offerId,evidenceId,id,hash,ct) is not null;
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){return false;}
        finally{if(temp is not null)try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
}
