# AGM-015 T02: advertising-agency reference family and a no-cost candidate path

Requested by 7526335474. This document is a proposal plus the minimal enabling change. It fabricates nothing: no reference, guidance, approval, producer or result.

## Finding

`MANIFEST.tsv` has 50 ACTIVE references and **no advertising or creative-services agency family**. Using the law reference (ACA-021-V1) for an agency brand would compare the work against an unrelated quality bar. Brief `fc1afa10-0cfb-4ca8-8439-915d07d9b86c` (ACA-021-V1) should therefore not be used to assess Alpha's own agency advertising.

## Proposed family (following the existing catalog conventions)

| Field | Proposed value |
|---|---|
| referenceId | `ACA-051-V1` |
| nicheNumber | `51` |
| nicheKey | `advertising-agency` |
| nicheName | `Advertising / Creative-Services Agency` |
| expectedFile | the owner's uploaded file name in `inbox/` |
| lifecycle / status | `CANDIDATE` / `AWAITING_UPLOAD`, then `UPLOADED` once the file exists |
| learn / doNotCopy | **owner-written**, never invented |
| provenanceSource / ownership | `owner-upload` / `owner` (or the actual rights holder) |
| approvedOn / approvingAuthority / permittedInternalUse | only at the owner's explicit acceptance: `Academy quality reference` |

This change records the need as the OPEN owner input `ACA-AGENCY-REFERENCE` in `OWNER-NEEDS.tsv` (the existing convention: a blank entry stays blank). The manifest is **not** changed, so the live roster, retrieval and verifier stay exactly at 50 ACTIVE references.

**When the owner supplies the authorized artwork and guidance:**
1. Add the file to `creative-academy/inbox/` and the row to `MANIFEST.tsv` as `CANDIDATE`.
2. Add `advertising-agency` to `NicheCatalog`.
3. After the owner's explicit acceptance, set the row to `ACTIVE` with the approval metadata. In the same reviewed change, update `scripts/verify-academy-manifest.py` and the roster-count tests from 50 to 51.

Only an ACTIVE reference is retrievable, so no brief can use the family before acceptance.

## No-cost internal candidate preparation path (implemented)

The internal console (`/internal-academy-assessment.html`) now offers **Compose preview → Upload composed draft**. It uses the existing deterministic `AlphaTemplateComposer.render` (`/ad-composer.js`, already served to staff in restricted mode):
- **Inputs:** the brief's **confirmed** Brand DNA (brand name, colors, market) and the open brief's headline and CTA.
- **No external inputs:** no AI, provider, network, reference image or external asset.
- **Draft marking:** the PNG itself is stamped "DRAFT CREATIVE • HUMAN REVIEW REQUIRED • NOT A LIVE AD".

**Provenance is exact.**
- The signed-in operator is the producer.
- The candidate is labelled `Offline template draft (...)`.
- Its notes name the composer and the confirmed Brand DNA ID.

The independent reviewer then records an **honest** result. A template draft may well be REVISE or FAIL against the reference bar, and the gate-based correction plan follows; no PASS is required or implied.

**The other legitimate path is unchanged:** a held, `CLEARED_FOR_CLIENT` Factory parent imported under a brief whose family **actually matches** the artwork's reference (Devin's selection). Its producer stays **UNVERIFIED** unless existing evidence establishes it, and it is never attributed to the operator.
