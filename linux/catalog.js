import {createHash} from 'node:crypto';
import {execFileSync} from 'node:child_process';
import {readFileSync,writeFileSync,mkdirSync,rmSync} from 'node:fs';
import {strict as assert} from 'node:assert';

const {version} = JSON.parse(readFileSync('package.json'));
assert.match(version,/^\d+\.\d+\.\d+$/);
const project = readFileSync('plugin/Jellyfin.Plugin.Everycast.csproj','utf8');
assert.ok(project.includes('<Version>'+version+'.0</Version>'));
const guid = readFileSync('plugin/Plugin.cs','utf8').match(/Guid Id => new\("([a-f0-9-]+)"\)/)[1];
const repo = process.env.GITHUB_REPOSITORY || 'taavisalo/everycast';
const release = 'https://github.com/'+repo+'/releases/download/v'+version+'/';
mkdirSync('dist',{recursive:true});
for (const [server,framework,abi] of [['12.4','net10.0','12.4.0.0'],['10.11.5','net9.0','10.11.5.0']]) {
  const name = 'Everycast-'+server+'.zip';
  const archive = 'dist/'+name;
  const dll = 'Jellyfin.Plugin.Everycast.dll';
  rmSync(archive,{force:true});
  execFileSync('zip',['-qj',archive,'plugin/bin/Release/'+framework+'/'+dll]);
  assert.equal(execFileSync('unzip',['-Z1',archive],{encoding:'utf8'}).trim(),dll);
  // Jellyfin's installation manager requires an MD5 checksum of the exact ZIP.
  const checksum = createHash('md5').update(readFileSync(archive)).digest('hex');
  const manifest = [{
    name:'Everycast',guid,owner:repo.split('/')[0],category:'General',
    overview:'Cast from Jellyfin Web using the Everycast bridge.',
    description:'Discover local Cast receivers and stream directly from Jellyfin. No separate service required.',
    versions:[{version:version+'.0',targetAbi:abi,sourceUrl:release+name,checksum,
      timestamp:new Date().toISOString(),changelog:'Everycast for Jellyfin '+server}]
  }];
  writeFileSync('dist/manifest-'+server+'.json', JSON.stringify(manifest,null,2)+'\n');
}
