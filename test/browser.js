import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {runInNewContext} from 'node:vm';

const elements = {};
const root = {
  querySelectorAll: () => [],
  querySelector: key => elements[key] ??= {
    parentElement:{}, showModal(){},
    replaceChildren(first) { this.value = first?.value ?? ''; }
  }
};
const actions = [];
let loaded;
const cast = {
  isAvailable:true, SessionRequest:class {},
  media:{MediaInfo:class {},LoadRequest:class {constructor(media){this.media=media}}},
  requestSession(ok) {
    ok({receiver:{friendlyName:'Room TV'},loadMedia(request,done){ loaded=request; done(); }});
  }
};
const replies = {
  DEVICES:[], INFO:{resume:42,sources:[{id:'one',audio:[],subtitles:[]}]},
  PREPARE:{contentId:'https://example.org/everycast/media/ticket/master.m3u8'}
};
runInNewContext(readFileSync('src/web.js','utf8'), {
  window:{chrome:{cast},ApiClient:{accessToken:()=>'token'}},
  navigator:{presentation:{}},location:{protocol:'https:',hash:'#/details?id='+'a'.repeat(32)},
  document:{...root,getElementById(){},body:{append(){}},addEventListener(){},
    createElement:()=>({attachShadow:()=>root})},
  Option:class {constructor(label,value){this.value=value}},
  URLSearchParams,addEventListener(){},setInterval(){},
  async fetch(url,{body}) {
    const {action} = JSON.parse(body);
    actions.push(action);
    return {ok:true,json:()=>replies[action]};
  }
});
await elements['#open'].onclick();
assert.equal(elements.section.hidden,false);
await elements['#start'].onclick();
assert.equal(loaded.currentTime,42);
assert.equal(loaded.media.contentId,replies.PREPARE.contentId);
cast.requestSession = (_,cancel) => cancel({code:'cancel'});
await elements['#start'].onclick();
assert.deepEqual(actions,['DEVICES','INFO','PREPARE']);
