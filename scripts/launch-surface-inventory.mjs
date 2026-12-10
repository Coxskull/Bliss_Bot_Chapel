import {readFile, readdir, writeFile} from 'node:fs/promises';
import {resolve, dirname} from 'node:path';
import {fileURLToPath} from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const input = process.argv[2];
if (!input) throw Error('Supply the JSON exported by LaunchRouteInventoryTests.');
const inventory = JSON.parse(await readFile(resolve(input), 'utf8'));
const controllers = [];
async function controllerSources(directory, prefix = 'Bliss.Api/') {
  for (const entry of await readdir(directory, {withFileTypes:true})) {
    if (entry.isDirectory() && !['bin','obj'].includes(entry.name))
      await controllerSources(resolve(directory,entry.name), prefix+entry.name+'/');
    else if (entry.isFile() && (entry.name.endsWith('Controller.cs') || prefix === 'Bliss.Api/Controllers/' && entry.name.endsWith('.cs')))
      controllers.push({file:prefix+entry.name,source:await readFile(resolve(directory,entry.name),'utf8')});
  }
}
await controllerSources(resolve(root,'Bliss.Api'));
const csv = value => '"' + String(value ?? '').replaceAll('"', '""') + '"';
const lines = [['method','route','controller.action','source','declared authorization','constructor dependencies','direct DbContext sets','referenced auth switches','advertiser gate','creator/staff gate'].map(csv).join(',')];
for (const row of inventory.rows) {
  const owner = controllers.find(c => new RegExp('class\\s+' + row.controller + 'Controller\\b').test(c.source));
  if (!owner) throw Error('Missing source for ' + row.controller);
  const sets = [...new Set([...owner.source.matchAll(/\b_?db\.(\w+)/g)].map(m => m[1]))]
    .filter(s => !['Database','SaveChangesAsync','Entry','Set'].includes(s)).sort();
  const switches = [...new Set([...owner.source.matchAll(/\bauth\.(\w+Requested|Enabled|SupabaseEnabled)/g)].map(m => m[1]))].sort();
  lines.push([row.method,row.path,row.controller+'.'+row.action,owner.file,
    row.declaredAuthorization,row.dependencies.join('; '),sets.join('; '),switches.join('; '),row.advertiserGate,row.creatorStaffGate].map(csv).join(','));
}
await writeFile(resolve(root, 'docs/bliss/launch-controller-routes.csv'), lines.join('\n')+'\n');

const pages = [];
async function walk(directory, prefix = '') {
  for (const entry of await readdir(directory, {withFileTypes:true})) {
    const relative = prefix + entry.name;
    if (entry.isDirectory()) await walk(resolve(directory,entry.name), relative+'/');
    else if (entry.name.endsWith('.html')) {
      const source = await readFile(resolve(directory,entry.name),'utf8');
      const title = source.match(/<title>([\s\S]*?)<\/title>/i)?.[1]?.replaceAll('|','/') ?? '';
      const scripts = [...source.matchAll(/<script\b[^>]*src="([^"]+)"/g)].map(m=>m[1]);
      const endpoints = [...source.matchAll(/data-endpoint="([^"]+)"/g)].map(m=>m[1]);
      pages.push({relative,title,scripts,endpoints});
    }
  }
}
await walk(resolve(root,'frontend/public'));
await walk(resolve(root,'frontend/operations'),'operations/');
pages.sort((a,b)=>a.relative.localeCompare(b.relative));
let report = '# Launch HTML source inventory\n\n' + pages.length + ' HTML documents at this branch (' + (pages.length-3) + ' existing, 3 access/readback pages). '
  + inventory.actionCount + ' registered MVC actions, ' + inventory.rows.length + ' method/route rows. '
  + 'This is source inventory, not hosted acceptance or operational completion.\n\n'
  + '| Document | Title | Browser services / scripts | Form endpoint |\n|---|---|---|---|\n';
for (const page of pages) report += '| `/'+page.relative+'` | '+page.title+' | '+(page.scripts.map(s=>'`'+s+'`').join(', ')||'Presentation / inline code, inspect source')+' | '+(page.endpoints.map(s=>'`'+s+'`').join(', ')||'See script or no form')+' |\n';
report += '\n## Interpretation\n\nThe controller CSV comes from actual registered MVC action descriptors, not a text count. Constructor dependencies and direct `db` references identify services and storage ownership, not proof of runtime connectivity. Auth-switch references are controller-wide, not a claim that every switch applies to every action. Declared authorization is metadata only: controller/service issuer, membership, tenant, consent and capability checks still apply.\n\nGate columns evaluate the unchanged advertiser-only and creator-plus-staff modes, with MCP/webhook options off and no internal Academy workspace configured. Parameterized Academy paths require an exact configured workspace and verified staff/assigned reviewer identity; the generic route template is not an allowed URL. False does not mean absent code, and true does not mean public data or an enabled feature. The release plan and per-feature dependencies are in `launch-route-service-matrix.md`.\n';
await writeFile(resolve(root,'docs/bliss/launch-html-inventory.md'),report);
console.log(JSON.stringify({htmlPages:pages.length,registeredActions:inventory.actionCount,methodRouteRows:inventory.rows.length}));
