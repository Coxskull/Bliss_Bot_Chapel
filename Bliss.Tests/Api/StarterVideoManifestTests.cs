using Bliss.Api.Operations;
namespace Bliss.Tests.Api;
public sealed class StarterVideoManifestTests
{
    [Fact]
    public void Shared_spec_is_explicit_and_hash_bound_without_assuming_a_fixed_duration()
    {
        var a=new StarterVideoManifest.Spec(1080,1920,8000,"h264");
        var b=new StarterVideoManifest.Spec(1920,1080,12000,"h264");
        Assert.True(StarterVideoManifest.ValidSpec(a));Assert.True(StarterVideoManifest.ValidSpec(b));
        Assert.NotEqual(StarterVideoManifest.SpecDigest(a),StarterVideoManifest.SpecDigest(b));
        Assert.Equal(ControlledAiService.Hash("{\"width\":1080,\"height\":1920,\"durationMilliseconds\":8000,\"codec\":\"h264\"}"),StarterVideoManifest.SpecDigest(a));
        Assert.False(StarterVideoManifest.ValidSpec(a with{Width=1079}));
        Assert.False(StarterVideoManifest.ValidSpec(a with{Codec="unknown"}));
        Assert.Equal("short_vertical_or_social_video",StarterVideoManifest.OutputId);
        Assert.Equal(8*1024*1024,StarterVideoManifest.MaxVideoBytes);
    }
}
