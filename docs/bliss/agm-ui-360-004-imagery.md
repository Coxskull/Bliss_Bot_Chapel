# AGM-UI-360-004 homepage imagery

Original artwork for the corporate (`global-media.html`) and application (`index.html`) homepages. It replaces the line-only hero globe and card outlines.

## Provenance
- Generated for this project with Factory's image-generation tool on 2026-12-11 from text briefs only (no reference images, logos, people or third-party assets). Prompts excluded text, numbers, logos and lookalike faces.
- The owner's mockup was not copied. The artwork contains no statistics, unread badges or "online" indicators.
- Business meanings: Wedding Planner art shows advertiser–creator commercial matching (no wedding imagery). Fishing Fleet art shows prospect discovery on a map (no marine imagery).
- The Advertising Real Estate art shows a generic, fictional streamer with empty placement zones. It is not a real creator or booked placement.

## Delivery
- Local files only under `frontend/public/assets/agx/`, in AVIF with a WebP fallback, at two widths each. No third-party image host or WebGL.
- The hero globe is eager (`fetchpriority="high"`). Card images use `loading="lazy"`, explicit dimensions and descriptive `alt` text.
- Railway serves only the exact file names in `Bliss.Api/Runtime/PublicArtwork.cs` (GET/HEAD). The Vercel build copies the same list.
- Motion: a slow globe drift, rotating SVG orbit rings, a small pointer parallax (fine pointers only) and card hover zoom. All are disabled under `prefers-reduced-motion: reduce`.

## Asset sizes (bytes)
| Asset | 480/560 AVIF | 480/560 WebP | 800/1120 AVIF | 800/1120 WebP |
|---|---:|---:|---:|---:|
| globe | 27,768 | 49,990 | 84,637 | 165,196 |
| chapel | 18,390 | 36,956 | 37,445 | 82,268 |
| askalpha | 12,978 | 27,016 | 24,000 | 55,294 |
| academy | 18,190 | 36,772 | 37,469 | 80,706 |
| matchmaking | 14,508 | 28,736 | 28,856 | 60,542 |
| fleet | 20,456 | 37,742 | 47,313 | 88,542 |
| realestate | 11,388 | 22,922 | 20,673 | 45,336 |

All 28 files total 1,222,089 bytes. A browser downloads one format and width per image. A 1440px desktop at 1x pixel density loaded about 124 KB of AVIF for the globe and six cards. Each file is capped at 200 KB by `scripts/agm-ui360-artwork.test.mjs`.

## Evidence
- `evidence/agm-ui360-004-desktop-before-after.jpg`: 1440px, live production before (left) and this branch after (right), corporate (top) and app (bottom).
- `evidence/agm-ui360-004-mobile-before-after.jpg`: 390px, corporate before/after, app before/after, then the app's Ask Alpha mobile sheet.
- `evidence/agm-ui360-004-ecosystem-cards.jpg`: corporate ecosystem cards at 1440px.
