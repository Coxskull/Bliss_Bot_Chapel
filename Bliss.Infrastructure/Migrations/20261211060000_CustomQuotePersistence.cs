using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Bliss.Infrastructure.Migrations;
// Issue #891 stage 2: append-only persistence for individualized country-native quote offers, acceptances and
// provider receipt outcomes (schema "commercial"). No endpoint reads or writes it until a later reviewed stage.
[DbContext(typeof(BlissDbContext))]
[Migration("20261211060000_CustomQuotePersistence")]
public sealed partial class CustomQuotePersistence:Migration
{
 protected override void Up(MigrationBuilder migrationBuilder)
 {
  using var stream=typeof(CustomQuotePersistence).Assembly.GetManifestResourceStream("Bliss.CustomQuotePersistenceV1.sql")??throw new InvalidOperationException("Custom quote persistence migration resource missing.");
  using var reader=new StreamReader(stream);migrationBuilder.Sql(reader.ReadToEnd());
 }
 protected override void Down(MigrationBuilder migrationBuilder)=>throw new InvalidOperationException("Commercial quote evidence cannot be dropped automatically; reviewed remediation is required.");
}
