import tls from 'node:tls';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';

const prefix = 'urn:x-cast:com.google.cast.';
const app = 'CC1AD845';

// Cast V2 uses a big-endian size followed by a protobuf CastMessage.
function integer(n) {
  const bytes = [];
  while (n >= 128) {
    bytes.push((n & 127) | 128);
    n >>>= 7;
  }
  return Buffer.from([...bytes, n]);
}

export function frame(from, to, ns, data) {
  function field(tag, value) {
    const bytes = Buffer.from(value);
    return Buffer.concat([Buffer.of(tag), integer(bytes.length), bytes]);
  }
  const msg = Buffer.concat([Buffer.of(8, 0), field(18, from), field(26, to),
    field(34, prefix + ns), Buffer.of(40, 0), field(50, JSON.stringify(data))]);
  const size = Buffer.alloc(4);
  size.writeUInt32BE(msg.length);
  return Buffer.concat([size, msg]);
}

export function decode(buf) {
  let pos = 0;
  function read() {
    let n = 0;
    for (let shift = 0; shift <= 28 && pos < buf.length; shift += 7) {
      const b = buf[pos++];
      n += (b & 127) * 2 ** shift;
      if (b < 128) return n;
    }
    throw Error('Invalid Cast number');
  }
  const fields = {};
  while (pos < buf.length) {
    const tag = read();
    if ((tag & 7) === 0) read();
    else if ((tag & 7) === 2) {
      const len = read();
      if (pos + len > buf.length) throw Error('Invalid Cast field');
      fields[tag] = buf.toString('utf8', pos, pos + len);
      pos += len;
    } else throw Error('Unknown wire type');
  }
  return { from: fields[18], ns: fields[34], data: fields[50] && JSON.parse(fields[50]) };
}

export async function cast(device, action, media, owns, position) {
  // Receivers use self-signed certificates. Optional SHA-256 pin per receiver.
  const socket = tls.connect({host: device.host, port: 8009, rejectUnauthorized: false});
  const sender = 'sender-' + randomUUID();
  const timer = setTimeout(() => socket.destroy(Error('Cast timeout')), 30000);
  const send = (to, ns, data) => socket.write(frame(sender, to, ns, data));
  let pending, id = 0, bytes = Buffer.alloc(0);
  socket.on('error', err => pending?.reject(err));
  socket.on('close', () => pending?.reject(Error('Cast disconnected')));
  socket.on('data', chunk => {
    try {
      bytes = Buffer.concat([bytes, chunk]);
      while (bytes.length >= 4) {
        const size = bytes.readUInt32BE();
        if (size > 1048576) throw Error('Oversized Cast frame');
        if (bytes.length < size + 4) break;
        const {from, data, ns} = decode(bytes.subarray(4, size + 4));
        bytes = bytes.subarray(size + 4);
        if (data?.type === 'PING') send(from, 'tp.heartbeat', {type:'PONG'});
        if (pending && data?.requestId === id && ns === prefix + pending.ns) {
          pending.resolve(data);
        }
      }
    } catch (e) { socket.destroy(e); }
  });
  async function request(to, ns, type, extra = {}) {
    if (socket.destroyed) throw Error('Cast disconnected');
    const result = await new Promise((resolve, reject) => {
      pending = {resolve, reject, ns};
      send(to, ns, {type, requestId: ++id, ...extra});
    });
    if (!result.status) throw Error('Cast rejected ' + type);
    return result.status;
  }
  const connect = to => send(to, 'tp.connection', {type:'CONNECT', origin:{}});
  try {
    await once(socket, 'secureConnect');
    if (device.pin && device.pin !== socket.getPeerCertificate().fingerprint256)
      throw Error('Cast certificate mismatch');
    connect('receiver-0');
    const receiver = type => request('receiver-0', 'receiver', type, {appId:app});
    const find = status => status.applications?.find(a => a.appId === app)?.transportId;
    let to = find(await receiver('GET_STATUS'));
    if (!to && action === 'LOAD') to = find(await receiver('LAUNCH'));
    if (!to) throw Error('No receiver app');
    connect(to);
    const command = (type, options) => request(to, 'media', type, options);
    let status;
    if (action === 'LOAD') {
      [status] = await command('LOAD', {media, currentTime:position, autoplay:true});
    } else {
      [status] = await command('GET_STATUS');
      if (!status || !owns(status.media?.contentId)) throw Error('No matching stream');
      if (action !== 'STATUS') {
        [status] = await command(action, {mediaSessionId:status.mediaSessionId,
          ...(action === 'SEEK' ? {currentTime:position} : {})});
      }
    }
    if (action !== 'STOP' && (!status || status.idleReason === 'ERROR'))
      throw Error('Media unavailable');
    return {state:status?.playerState ?? 'IDLE', position:status?.currentTime ?? 0};
  } finally {
    clearTimeout(timer);
    socket.destroy();
  }
}
