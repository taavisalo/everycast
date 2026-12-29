import {createServer} from 'node:http';
import {readFileSync} from 'node:fs';
import {Readable} from 'node:stream';
import {pipeline} from 'node:stream/promises';
import {isIP} from 'node:net';
import {cast} from './cast.js';
import {buildMedia, check, describe, tickets} from './media.js';

const script = readFileSync(new URL('./web.js',import.meta.url));
const actions = ['LOAD','PLAY','PAUSE','STOP','SEEK','STATUS'];

export function server(env, send = cast, fetcher = fetch) {
  const base = new URL(env.JELLYFIN_URL).href.replace(/\/$/,'');
  const publicUrl = new URL(env.PUBLIC_URL).origin;
  const devices = JSON.parse(env.CAST_DEVICES);
  check(Object.values(devices).length && Object.values(devices).every(d => isIP(d.host)));
  const links = tickets(base, publicUrl, Buffer.from(env.MEDIA_KEY,'hex'));

  async function proxy(req,res) {
    const grant = links.open(publicUrl + req.url);
    check(grant,403,'Expired or invalid link');
    res.setHeader('Access-Control-Allow-Origin','*');
    res.setHeader('Access-Control-Allow-Headers','Range, Content-Type, Accept, Origin');
    res.setHeader('Access-Control-Allow-Methods','HEAD, GET, OPTIONS');
    res.setHeader('Access-Control-Expose-Headers','Content-Length, Content-Range, Accept-Ranges');
    if (req.method === 'OPTIONS') return res.writeHead(204).end();
    check(['GET','HEAD'].includes(req.method),405);
    const headers = {'X-Emby-Token':grant.token, 'Accept-Encoding':'identity'};
    if (req.headers.range) headers.Range = req.headers.range;
    const controller = new AbortController();
    res.on('close', () => controller.abort());
    const upstream = await fetcher(grant.url, {headers,method:req.method,
      redirect:'error',signal:controller.signal});
    check(upstream.ok,upstream.status,'Stream unavailable');
    res.statusCode = upstream.status;
    if (new URL(grant.url).pathname.endsWith('.m3u8')) {
      res.setHeader('Content-Type','application/vnd.apple.mpegurl');
      if (req.method === 'HEAD') return res.end();
      return res.end(links.playlist(await upstream.text(),grant));
    }
    for (const name of ['content-type','content-length','content-range','accept-ranges'])
      if (upstream.headers.has(name)) res.setHeader(name,upstream.headers.get(name));
    if (!upstream.body) return res.end();
    await pipeline(Readable.fromWeb(upstream.body),res);
  }

  async function handle(req,res) {
    res.setHeader('Cache-Control','no-store');
    if (req.url === '/health') return res.end('ok');
    if (req.url === '/everycast/web.js')
      return res.writeHead(200,{'Content-Type':'text/javascript'}).end(script);
    if (req.url.startsWith('/everycast/media/')) return proxy(req,res);
    check(req.url === '/everycast/api' && req.method === 'POST',404);
    check(req.headers.origin === publicUrl,403,'Invalid origin');
    const token = req.headers['x-emby-token'];
    check(token,401,'Sign in to Jellyfin');
    let body = '';
    for await (const chunk of req) {
      body += chunk;
      check(body.length <= 4096,413);
    }
    let opts;
    try { opts = JSON.parse(body); } catch { check(false); }
    check(opts && typeof opts === 'object');
    const {action,id,device,position=0} = opts;
    async function jelly(path, payload) {
      const result = await fetcher(base + path,{
        headers:{'X-Emby-Token':token,'Content-Type':'application/json'},
        method:payload?'POST':'GET',body:JSON.stringify(payload),
        signal:AbortSignal.timeout(15000),redirect:'error'
      });
      check(result.ok, result.status,'Jellyfin denied or could not open this stream');
      return result.json();
    }
    const user = await jelly('/Users/Me');
    check(user.Id && user.Policy?.EnableMediaPlayback !== false,403,'Playback disabled');
    const reply = value => res.writeHead(200,{'Content-Type':'application/json'}).end(JSON.stringify(value));
    if (action === 'CURRENT') {
      check(typeof opts.deviceId === 'string' && opts.deviceId.length > 0);
      const sessions = await jelly('/Sessions?deviceId=' + encodeURIComponent(opts.deviceId));
      const session = sessions.find(s => s.UserId === user.Id && s.DeviceId === opts.deviceId);
      return reply({id:session?.NowPlayingItem?.Id});
    }
    if (action === 'DEVICES') return reply(Object.keys(devices));
    check(action === 'INFO' || (actions.includes(action) && Object.hasOwn(devices,device)));
    check(Number.isFinite(position) && position >= 0);
    let media;
    if (action === 'INFO' || action === 'LOAD') {
      check(typeof id === 'string' && /^[a-f0-9]{32}$/i.test(id));
      const query = '?userId=' + encodeURIComponent(user.Id);
      const item = await jelly('/Items/'+id+query);
      check(item.Id === id && ['Video','Audio'].includes(item.MediaType) &&
        item.PlayAccess !== 'None',422,'Select a playable video or song');
      const info = await jelly('/Items/'+id+'/PlaybackInfo'+query,{
        UserId:user.Id,AutoOpenLiveStream:action === 'LOAD',
        ...(action === 'LOAD' && {MediaSourceId:opts.source})
      });
      check(info.MediaSources?.length,422,'No playable source');
      if (action === 'INFO') return reply({title:item.Name, sources:describe(info),
        audioOnly:item.MediaType === 'Audio', live:item.Type === 'TvChannel',
        resume:(item.UserData?.PlaybackPositionTicks || 0)/1e7});
      media = buildMedia(base,item,info,opts,url => links.seal(url,token));
    }
    const owns = link => links.open(link)?.token === token;
    reply(await send(devices[device],action,media,owns,position));
  }

  return createServer((req,res) => {
    handle(req,res).catch(err => {
      if (res.headersSent) return res.destroy();
      const status = err.httpStatus || 502;
      console.log(JSON.stringify({event:'request_failed',status,code:err.code || err.name}));
      res.writeHead(status,{'Content-Type':'application/json'}).end(JSON.stringify({
        error:err.httpStatus ? err.message : 'Check receiver, Jellyfin and stream access'
      }));
    });
  });
}

if (import.meta.main) {
  const app = server(process.env);
  app.listen(Number(process.env.PORT || 8787),process.env.HOST || '127.0.0.1',
    () => console.log(JSON.stringify({event:'listening',port:app.address().port})));
  for (const signal of ['SIGINT','SIGTERM']) process.once(signal, () => {
    app.close();
    setTimeout(() => app.closeAllConnections(),5000).unref();
  });
}
