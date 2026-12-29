import {createCipheriv, createDecipheriv, randomBytes, randomUUID} from 'node:crypto';

export function check(ok, status = 400, message = 'Invalid selection') {
  if (!ok) throw Object.assign(Error(message), {httpStatus:status});
}

export function tickets(base, publicUrl, key) {
  check(key.length === 32);
  const prefix = publicUrl + '/everycast/media/';
  function seal(url, token, expires = Date.now() + 12 * 3600000) {
    const target = new URL(url);
    check(target.href.startsWith(base + '/') &&
      /^(videos|audio)\/[a-f0-9-]+\//i.test(target.href.slice(base.length + 1)), 403);
    for (const name of [...target.searchParams.keys()])
      if (name.toLowerCase() === 'api_key') target.searchParams.delete(name);
    const iv = randomBytes(12);
    const cipher = createCipheriv('aes-256-gcm', key, iv);
    const data = cipher.update(JSON.stringify([target.href, token, expires]));
    const bytes = Buffer.concat([iv, data, cipher.final(), cipher.getAuthTag()]);
    return prefix + bytes.toString('base64url') + '/' + target.pathname.split('/').pop();
  }
  function open(link) {
    try {
      if (!link.startsWith(prefix)) return;
      const bytes = Buffer.from(link.slice(prefix.length).split('/')[0], 'base64url');
      const cipher = createDecipheriv('aes-256-gcm', key, bytes.subarray(0,12));
      cipher.setAuthTag(bytes.subarray(-16));
      const [url,token,expires] = JSON.parse(Buffer.concat([
        cipher.update(bytes.subarray(12,-16)), cipher.final()]).toString());
      if (expires > Date.now() && url.startsWith(base + '/')) return {url,token,expires};
    } catch { return; }
  }
  function playlist(text, grant) {
    const rewrite = ref => seal(new URL(ref, grant.url), grant.token, grant.expires);
    check(text.startsWith('#EXTM3U'), 502, 'Invalid HLS');
    return text.split(/\r?\n/).map(line => {
      if (!line || line.startsWith('#'))
        return line.replace(/URI="([^"]+)"/g, (_, ref) => 'URI="' + rewrite(ref) + '"');
      return rewrite(line.trim());
    }).join('\n');
  }
  return {seal,open,playlist};
}

export const qualities = {auto:[1080,10000000], '1080p':[1080,6500000],
  '720p':[720,3500000], '480p':[480,1500000], '360p':[360,750000]};

export function describe(info) {
  return (info.MediaSources || []).map(s => ({
    id:s.Id, name:s.Name || s.Container || 'Default',
    audio:tracks(s,'Audio'), subtitles:tracks(s,'Subtitle'),
    defaultAudio:s.DefaultAudioStreamIndex, defaultSubtitle:s.DefaultSubtitleStreamIndex
  }));
}

function tracks(s,type) {
  return (s.MediaStreams || []).filter(t => t.Type === type && t.Index >= 0)
    .map(t => ({id:t.Index, label:t.DisplayTitle || t.Language || type + ' ' + t.Index}));
}

export function buildMedia(base, item, info, options, seal) {
  const source = info.MediaSources?.find(s => s.Id === options.source);
  check(source && Object.hasOwn(qualities,options.quality));
  const audio = item.MediaType === 'Audio';
  const live = item.Type === 'TvChannel' || source.IsInfiniteStream;
  check(!source.RequiresOpening || source.LiveStreamId, 422, 'This tuner requires a live session');
  const [height, bitrate] = qualities[options.quality];
  const params = new URLSearchParams({
    MediaSourceId:source.Id, PlaySessionId:info.PlaySessionId || randomUUID().replaceAll('-',''),
    DeviceId:'everycast-' + randomUUID(), AudioCodec:audio?'mp3':'aac',
    AudioBitRate:audio ? (height >= 1080 ? 320000 : height >= 720 ? 192000 : 128000) : 192000,
    MaxAudioChannels:2
  });
  if (source.LiveStreamId) params.set('LiveStreamId',source.LiveStreamId);
  if (options.audio != null) {
    check(tracks(source,'Audio').some(t => t.id === options.audio));
    params.set('AudioStreamIndex',options.audio);
  }
  if (!audio) {
    for (const [k,v] of Object.entries({VideoCodec:'h264', SegmentContainer:'ts',
      MaxHeight:height, MaxWidth:Math.ceil(height*16/9), VideoBitRate:bitrate,
      EnableAdaptiveBitrateStreaming:options.quality === 'auto', MinSegments:2,
      SegmentLength:4, RequireAvc:true, AllowVideoStreamCopy:options.quality === 'auto'}))
      params.set(k,v);
    if (options.subtitle != null) {
      check(tracks(source,'Subtitle').some(t => t.id === options.subtitle));
      params.set('SubtitleStreamIndex',options.subtitle);
      params.set('SubtitleMethod','Encode');
      params.set('AllowVideoStreamCopy','false');
    } else params.set('SubtitleStreamIndex','-1');
  }
  const path = audio ? '/Audio/'+item.Id+'/stream.mp3' : '/Videos/'+item.Id+'/master.m3u8';
  return {contentId:seal(base + path + '?' + params),
    contentType:audio?'audio/mpeg':'application/x-mpegURL',
    streamType:live?'LIVE':'BUFFERED', metadata:{metadataType:0,title:item.Name},
    ...(!audio && {hlsSegmentFormat:'ts', hlsVideoSegmentFormat:'mpeg2_ts'})};
}
