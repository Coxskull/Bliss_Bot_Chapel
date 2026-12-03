import test from "node:test";
import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
const html=readFileSync(new URL("../frontend/public/advertiser-dashboard.html",import.meta.url),"utf8");
const script=readFileSync(new URL("../frontend/public/advertiser-campaign-drafts.js",import.meta.url),"utf8");
test("campaign search and readback are private, bounded and independent of writes",()=>{
 for(const id of ["draft-search","draft-refresh","draft-count","draft-readback"])assert.match(html,new RegExp('id="'+id+'"'));
 assert.match(script,/search\.addEventListener\("input",filterCampaigns\)/);
 assert.match(script,/card\.dataset\.campaignSearch = \(row\.name \+ " " \+ row\.campaignId\)/);
 assert.match(script,/rows\.length <= 50/);
 assert.match(script,/row\.status === "DRAFT"/);
 assert.match(script,/sequence === loadSequence && !el\("profile-panel"\)\.hidden/);
 assert.match(script,/generation\+\+; loadSequence\+\+; csrf = null/);
 assert.match(script,/if \(!validRows\(rows\)\) throw Error\("readback"\)/);
 assert.match(script,/Saving is paused until verification succeeds/);
 assert.doesNotMatch(script,/localStorage|sessionStorage/);
});

test("private video playback retains exact custody and receipt boundaries",()=>{
 const section=script.slice(script.indexOf('if(result.privateCopyAccessEnabled===true'),script.indexOf('if(ack==null&&'));
 assert.match(section,/action:"DOWNLOAD_PACKAGE_OUTPUT"/);
 assert.match(section,/packageManifestSha256:ev\.manifestSha256/);
 assert.match(section,/packageOutputId:output\.id/);
 assert.match(section,/crypto\.subtle\.digest\("SHA-256",bytes\)/);
 assert.ok(section.indexOf('if(digest!==output.sha256)')<section.indexOf('video.src=url'));
 assert.match(section,/isVideo\?"video\/mp4"/);
 assert.match(section,/isImage\?16\*1024\*1024:isVideo\?8\*1024\*1024:128\*1024/);
 assert.match(section,/total>max\|\|!currentCopy\(\)/);
 assert.match(section,/video\.controls=true/);
 assert.match(section,/video\.playsInline=true/);
 assert.match(section,/loadedmetadata/);
 assert.match(section,/No receipt or approval recorded/);
 assert.doesNotMatch(section,/serviceOffer\("(?:ACK_PACKAGE|APPROVE_PACKAGE)"\)|\.autoplay\s*=/);
 assert.match(script,/packageEpoch\+\+/);
 assert.match(script,/for\(const url of packageUrls\)URL\.revokeObjectURL\(url\)/);
 assert.match(script,/offerButton\.disabled=true;resetPackageMedia\(\)/);
});
