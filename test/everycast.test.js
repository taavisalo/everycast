import test from 'node:test';
import assert from 'node:assert/strict';
import {EventEmitter, once} from 'node:events';
import {Readable, Writable} from 'node:stream';
import {randomBytes} from 'node:crypto';
import tls from 'node:tls';
import {frame,decode,cast} from '../src/cast.js';
import {server} from '../src/server.js';
import {tickets,buildMedia} from '../src/media.js';

const base = 'http://jf:8096/jellyfin', origin = 'https://media.example';
const key = randomBytes(32);
const links = tickets(base,origin,key);
const id = 'a'.repeat(32);
const token = 'session-not-for-tv';
const info = {MediaSources:[{Id:id,MediaStreams:[
  {Type:'Audio', Index:0},{Type:'Subtitle',Index:4,Codec:'pgssub'}]}]};
const opts = {id,device:'Room',source:id,audio:0,subtitle:4,quality:'720p',position:43};
const item = {Id:id,Name:'Film',MediaType:'Video'};

test('HLS preserves track zero, burns subtitles and limits video', () => {
  const media = buildMedia(base,item,info,opts,x=>x);
  const p = new URL(media.contentId).searchParams;
  assert.equal(p.get('SubtitleMethod'),'Encode');
  assert.equal(p.get('AudioStreamIndex'),'0');
  assert.equal(p.get('MaxHeight'),'720');
  assert.equal(p.get('AllowVideoStreamCopy'),'false');
  for (const change of [{audio:3},{subtitle:0},{quality:'bad'},{source:'unknown'}])
    assert.throws(()=>buildMedia(base,item,info,{...opts,...change},x=>x));
  const off = buildMedia(base,item,info,{...opts,subtitle:null},x=>x);
  assert.match(off.contentId,/SubtitleStreamIndex=-1/);
});
test('audio, live and alternate sources', () => {
  const audio = buildMedia(base,{...item,MediaType:'Audio'},info,opts,x=>x);
  assert.match(audio.contentId,/stream.mp3.*AudioBitRate=192000/);
  const live = buildMedia(base,{...item,Type:'TvChannel'},
    {MediaSources:[{Id:'other'},{...info.MediaSources[0],LiveStreamId:'stream'}]},opts,x=>x);
  assert.equal(live.streamType,'LIVE');
  assert.match(live.contentId,/LiveStreamId=stream/);
});
test('links expire, reject tampering and scope nested HLS URLs', () => {
  const url = base+'/Videos/'+id+'/master.m3u8';
  const link = links.seal(url,token);
  assert.equal(links.open(links.seal(url,token,1)),undefined);
  assert.equal(links.open(link.replace('/media/','/media/x')),undefined);
  const grant = links.open(link);
  const list = links.playlist('#EXTM3U\r\n#EXT-X-MAP:URI="init.mp4"\nmain.m3u8?api_key='+token,grant);
  assert.ok(!list.includes(token));
  assert.equal(links.open(list.match(/URI="(.+)"/)[1]).url,url.replace('master.m3u8','init.mp4'));
  assert.equal(links.open(list.split('\n')[2]).url,url.replace('master','main'));
  for (const ref of ['https://elsewhere/spy','../../Users/Me'])
    assert.throws(()=>links.playlist('#EXTM3U\n'+ref,grant));
});

test('Cast launches default receiver, handles fragmented frames, checks ownership before pause',async t=>{
  const sent = [];
  t.mock.method(tls,'connect',()=>{
    const socket = new EventEmitter();
    socket.destroy = ()=>{socket.destroyed=true};
    socket.write = bytes=>{
      assert.equal(bytes.readUInt32BE(),bytes.length-4);
      const {data,ns,from} = decode(bytes.subarray(4));
      sent.push(data);
      if (!data.requestId) return;
      const status = ns.endsWith('.receiver') ? {applications:data.type === 'LAUNCH' || sent.length > 6 ?
        [{appId:'CC1AD845',transportId:'app'}]:[]} :
        [{mediaSessionId:7,playerState:'PLAYING',media:{contentId:'owned'}}];
      const response = frame('receiver-0',from,ns.split('cast.')[1],{status,requestId:data.requestId});
      queueMicrotask(()=>{socket.emit('data',response.subarray(0,3));socket.emit('data',response.subarray(3))});
    };
    queueMicrotask(()=>socket.emit('secureConnect'));
    return socket;
  });
  await cast({},'LOAD',{contentId:'x'.repeat(800)},()=>true,43);
  assert.equal(sent.at(-1).currentTime,43);
  await assert.rejects(cast({},'PAUSE',null,()=>false),/matching/);
  await cast({},'PAUSE',null,x=>x==='owned');
  assert.equal(sent.filter(s=>s.type==='PAUSE').length,1);
  assert.equal(sent.at(-1).mediaSessionId,7);
});

test('API through playlist and segment relay, with origin and device checks',async()=>{
  let contentId;
  const app = server({JELLYFIN_URL:base,PUBLIC_URL:origin,CAST_DEVICES:'{"Room":{"host":"192.0.2.1"}}',
    MEDIA_KEY:key.toString('hex')},async (device,action,media,owns)=>{
    contentId = media.contentId;
    assert.ok(owns(contentId));
    return {state:'PLAYING'};
  },async (url,{headers})=>{
    assert.equal(headers['X-Emby-Token'],token);
    if(url.endsWith('/Users/Me')) return Response.json({Id:'user'});
    if(url.includes('PlaybackInfo')) return Response.json(info);
    if(url.includes('/Items/')) return Response.json(item);
    if(url.includes('master.m3u8')) return new Response('#EXTM3U\nhls1/main/0.ts');
    assert.equal(headers.Range,'bytes=0-1');
    return new Response('ok',{status:206,headers:{'Content-Range':'bytes 0-1/9'}});
  });
  async function request(body,link,site=origin) {
    const req = Readable.from([JSON.stringify(body)]);
    req.url = link ? new URL(link).pathname : '/everycast/api';
    req.headers = {origin:site,'x-emby-token':token,range:'bytes=0-1'};
    req.method = link?'GET':'POST';
    let text='';
    const res = new Writable({write(chunk,enc,next){text+=chunk;next()}});
    res.setHeader = (k,v)=>res[k]=v;
    res.writeHead = s=>{res.statusCode=s;return res};
    app.emit('request',req,res);
    await once(res,'finish');
    return {status:res.statusCode,text,res};
  }
  assert.equal((await request(opts,null,'https://other.example')).status,403);
  assert.equal((await request({...opts,action:'LOAD',device:'unknown'})).status,400);
  assert.equal(JSON.parse((await request({...opts,action:'INFO'})).text).title,'Film');
  assert.equal((await request({...opts,action:'LOAD'})).status,200);
  assert.ok(!contentId.includes(token));
  const playlist = await request({},contentId);
  const part = await request({},playlist.text.split('\n')[1]);
  assert.equal(part.text,'ok');
  assert.equal(part.status,206);
  assert.equal(part.res['content-range'],'bytes 0-1/9');
});
