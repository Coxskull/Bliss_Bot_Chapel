using System.Security.Cryptography;
using System.Text;
using Bliss.Api.Operations;

// This program is compiled from the production custody source and run only in
// disposable, network-disabled CI containers. No customer or database access.
if (!OperatingSystem.IsLinux() || !StarterPackageFileCustody.Enabled ||
    Environment.GetEnvironmentVariable("STARTER_CUSTODY_CI_FIXTURE") != "YES" ||
    args.Length != 1 || (args[0] != "write" && args[0] != "read"))
    throw new InvalidOperationException("Isolated fixture invocation required.");

var offer = Guid.Parse("f1c71000-0000-4000-8000-000000000001");
var evidence = Guid.Parse("f1c71000-0000-4000-8000-000000000002");
var otherOffer = Guid.Parse("f1c71000-0000-4000-8000-000000000003");
var revision = Guid.Parse("f1c71000-0000-4000-8000-000000000004");
const string root = "/data/starter-package-files";
var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR4sAAAAASUVORK5CYII=");
// The workflow renders an original fictional H.264 clip using the exact
// container's FFmpeg, and independently decodes the persisted bytes on reopen.
var media = new FileInfo("/fixture/fictional-vertical.mp4");
if (!media.Exists || media.Length < 1024 || media.Length > StarterPackageFileCustody.MaxBytes)
    throw new InvalidOperationException("Expected bounded playable fixture.");
byte[] mp4 = await File.ReadAllBytesAsync(media.FullName);
(string Id, byte[] Bytes)[] files = [
    ("static_or_carousel_creative_1", png),
    ("static_or_carousel_creative_2", png),
    ("short_vertical_or_social_video", mp4),
    ("advertising_copy_set_1", Encoding.UTF8.GetBytes("Fictional headline.")),
    ("advertising_copy_set_2", Encoding.UTF8.GetBytes("Fictional primary copy.")),
    ("advertising_copy_set_3", Encoding.UTF8.GetBytes("Fictional call to action."))
];
var ct = CancellationToken.None;
string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
void Require(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
if (args[0] == "write")
{
    Require(Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any(),
        "Expected fresh isolated fixture directory");
    foreach (var (id, bytes) in files)
    {
        Require(await StarterPackageFileCustody.Store(offer,evidence,id,Hash(bytes),bytes,ct),"Initial copy failed");
        Require(await StarterPackageFileCustody.Store(offer,evidence,id,Hash(bytes),bytes,ct),"Identical retry failed");
    }
    var changed = Encoding.UTF8.GetBytes("Different fictional copy.");
    Require(!await StarterPackageFileCustody.Store(offer,evidence,"advertising_copy_set_1",Hash(changed),changed,ct),
        "Immutable overwrite was accepted");
    Require(await StarterPackageFileCustody.Store(offer,revision,"advertising_copy_set_1",Hash(changed),changed,ct),
        "Distinct revision write failed");
    Require(!await StarterPackageFileCustody.Store(offer,evidence,"../private",Hash(changed),changed,ct),
        "Unexpected output identifier accepted");
}
foreach (var (id, bytes) in files)
{
    var actual = await StarterPackageFileCustody.Read(offer,evidence,id,Hash(bytes),ct);
    Require(actual is not null && actual.SequenceEqual(bytes),"Original exact bytes missing");
    Require(await StarterPackageFileCustody.Read(offer,evidence,id,new string('0',64),ct) is null,"Wrong hash accepted");
    Require(await StarterPackageFileCustody.Read(otherOffer,evidence,id,Hash(bytes),ct) is null,"Wrong offer path returned bytes");
}
var revised = Encoding.UTF8.GetBytes("Different fictional copy.");
var revisionCopy = await StarterPackageFileCustody.Read(offer,revision,"advertising_copy_set_1",Hash(revised),ct);
Require(revisionCopy is not null && revisionCopy.SequenceEqual(revised),"Revision bytes missing");
Require(Directory.EnumerateFiles(Path.Combine(root,offer.ToString("N"),evidence.ToString("N"))).Count()==6,
    "Expected exactly six immutable originals");
Console.WriteLine(args[0] == "write" ? "STARTER_CUSTODY_FIXTURE_WRITE_PASS" : "STARTER_CUSTODY_FIXTURE_REOPEN_PASS");
