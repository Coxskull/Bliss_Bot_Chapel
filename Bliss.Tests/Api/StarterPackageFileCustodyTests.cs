using System.Security.Cryptography;
using System.Text;
using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Microsoft.AspNetCore.Http;
namespace Bliss.Tests.Api;
public sealed class StarterPackageFileCustodyTests
{
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    [Fact]
    public void Accepts_exact_utf8_copy_and_rejects_hash_and_type_mismatch()
    {
        var bytes=Encoding.UTF8.GetBytes("Fictional copy example.");
        Assert.True(StarterPackageFileCustody.Valid("advertising_copy_set_1",Hash(bytes),bytes));
        Assert.False(StarterPackageFileCustody.Valid("advertising_copy_set_1",new string('0',64),bytes));
        Assert.False(StarterPackageFileCustody.Valid("static_or_carousel_creative_1",Hash(bytes),bytes));
        Assert.False(StarterPackageFileCustody.Valid("../private",Hash(bytes),bytes));
        byte[] invalid=[0xff,0xfe];
        Assert.False(StarterPackageFileCustody.Valid("advertising_copy_set_1",Hash(invalid),invalid));
        byte[] tooLarge=new byte[StarterPackageFileCustody.MaxBytes+1];
        Assert.False(StarterPackageFileCustody.Valid("short_vertical_or_social_video",Hash(tooLarge),tooLarge));
    }
    [Fact]
    public void Custody_budget_preserves_shared_volume_headroom()
    {
        const long cap=StarterPackageFileCustody.MaxCustodyBytes;
        const long reserve=StarterPackageFileCustody.ReservedFreeBytes;
        Assert.True(StarterPackageFileCustody.FitsBudget(cap-1,reserve+1,1));
        Assert.False(StarterPackageFileCustody.FitsBudget(cap,reserve+1,1));
        Assert.False(StarterPackageFileCustody.FitsBudget(0,reserve,1));
        Assert.False(StarterPackageFileCustody.FitsBudget(-1,reserve+1,1));
        Assert.False(StarterPackageFileCustody.FitsBudget(0,long.MaxValue,StarterPackageFileCustody.MaxOriginalArtworkBytes+1));
    }
    [Fact]
    public void Original_artwork_capacity_matches_generated_provider_limit_without_expanding_video_uploads()
    {
        Assert.Equal(Bliss.Domain.CreativeAcademy.CandidatePng.MaxGeneratedBytes,StarterPackageFileCustody.MaxOriginalArtworkBytes);
        Assert.Equal(16*1024*1024,StarterPackageFileCustody.MaxFileBytes("static_or_carousel_creative_1"));
        Assert.Equal(8*1024*1024,StarterPackageFileCustody.MaxFileBytes("short_vertical_or_social_video"));
        Assert.True(StarterPackageFileCustody.FitsBudget(0,StarterPackageFileCustody.ReservedFreeBytes+16*1024*1024,16*1024*1024));
        Assert.False(StarterPackageFileCustody.FitsBudget(StarterPackageFileCustody.MaxCustodyBytes-1, long.MaxValue,16*1024*1024));
    }
    [Fact]
    public void Route_is_staff_only_post()
    {
        var path=new PathString("/api/internal/creative-preparation/starter-package-file");
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",path));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST",path,staffCreativePreparationEnabled:true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET",path,staffCreativePreparationEnabled:true));
    }
}
