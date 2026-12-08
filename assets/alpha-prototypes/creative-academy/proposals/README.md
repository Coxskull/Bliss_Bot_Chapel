# Academy reference proposals

Files here are **proposals for owner acceptance**. The Academy never reads this folder: it is not the manifest, not the inbox, and nothing here is retrievable or ACTIVE.

## ACA-051-V1: Advertising / Creative-Services Agency

| Item | Value |
|---|---|
| Artwork | `ACA-051-V1-proposed.png` (1600×1000, rendered from `ACA-051-V1-proposed.svg` with `rsvg-convert`) |
| SHA-256 (PNG) | `40ff9a6c7ab78151b7e53e08a642fcd0d877927e67135237f3cc66995b5e22f8` |
| Proposed manifest row and draft guidance | `ACA-051-V1-PROPOSAL.tsv`, with LEARN and DO NOT COPY marked **DRAFT FOR OWNER ACCEPTANCE** |

**Provenance (exact).** This is an original vector design authored in-session from Alpha's own approved identity: the brand system's navy `#071C3C` and gold `#D5A333`, the Inter typeface, and the ALPHA GLOBAL MEDIA name and taglines already on the approved logo. It uses no stock, third-party, AI-generated or provider image and no external asset. Its cost is $0.

**Purpose.** It is a quality bar for the missing advertising-agency family (owner need `ACA-AGENCY-REFERENCE`). It is not an advertisement to deliver, and it does not authorize generation, campaigns or sending.

**To accept (owner only).** Owner acceptance is explicit and is never inferred. If the owner accepts the artwork, ownership and guidance (edited as they see fit):
1. Copy the PNG to `creative-academy/inbox/`.
2. Add the row to `MANIFEST.tsv` as `CANDIDATE` / `UPLOADED`, with the owner's final LEARN and DO NOT COPY text and real provenance and ownership.
3. On acceptance, set `ACTIVE` with `approvedOn`, `approvingAuthority=owner` and `permittedInternalUse=Academy quality reference`. In that same reviewed change:
   - add `advertising-agency` to `NicheCatalog`;
   - move the verifier and roster tests from 50 to 51;
   - mark `ACA-AGENCY-REFERENCE` as SUPPLIED.

If the owner rejects or edits it, this folder is updated or removed; nothing else changes.

## Status: ACCEPTED and REGISTERED (2026-12-09)

The owner approved ACA-051-V1 in Factory #383 comment 7526927600. The owner confirmed ALPHA GLOBAL MEDIA ownership and permitted internal use, and accepted the LEARN and DO NOT COPY guidance.

**Registration:**
- The exact PNG (SHA-256 `40ff9a6c…`) is now `inbox/ACA-051-V1.png`.
- `MANIFEST.tsv` row 51 is ACTIVE / UPLOADED, with:
  - provenance `in-session-original-svg`;
  - ownership owner;
  - approved 2026-12-09 by owner;
  - permitted use: Academy quality reference only;
  - the accepted guidance, without the DRAFT prefix.
- `NicheCatalog` gains `advertising-agency`, and the verifier and roster expectations move to 51 (with the bytes pinned).
- `OWNER-NEEDS.tsv` marks `ACA-AGENCY-REFERENCE` as SUPPLIED.

`ReferenceLibrary.DoNotProduce` is unchanged. The files in this folder remain as the provenance source and are still never read by the Academy.
