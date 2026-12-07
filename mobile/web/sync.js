/* PaperTodo CrossSync v1 — Mobile Client Engine
 * Byte-for-byte compatible with PC PaperTodo (C# .NET 10 CrossSyncService):
 * - Protocol prefix: ptxs1
 * - AES-256-GCM E2EE (uses native Android bridge if available, else WebCrypto)
 * - Per-paper retained chunked topics (24 KB UTF-8 chunks) + manifest reconciliation + live delta
 * - HLC (hlc, rev, by) strict version ordering + 30-day Trash + 180-day purged tombstones
 */
(function (global) {
  'use strict';

  const PROTOCOL_PREFIX = 'ptxs1';
  const DEFAULT_BROKER = 'wss://broker-cn.emqx.io:8084/mqtt';
  const FALLBACK_BROKER = 'ws://broker-cn.emqx.io:8083/mqtt';
  const MAX_RAW_CHUNK_BYTES = 16 * 1024;
  const TRASH_RETENTION_MS = 30 * 24 * 60 * 60 * 1000;
  const PURGED_RETENTION_MS = 180 * 24 * 60 * 60 * 1000;

  const te = new TextEncoder();
  const td = new TextDecoder();

  function b64FromBytes(bytes) {
    let bin = '';
    const step = 0x8000;
    for (let i = 0; i < bytes.length; i += step) {
      bin += String.fromCharCode.apply(null, bytes.subarray(i, i + step));
    }
    return btoa(bin);
  }

  function bytesFromB64(b64) {
    const bin = atob(b64);
    const out = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
    return out;
  }

  function hexFromBytes(bytes) {
    let s = '';
    for (let i = 0; i < bytes.length; i++) {
      s += bytes[i].toString(16).padStart(2, '0');
    }
    return s;
  }

  function randomId(prefix) {
    const arr = new Uint8Array(8);
    if (global.crypto && global.crypto.getRandomValues) {
      global.crypto.getRandomValues(arr);
    } else {
      for (let i = 0; i < arr.length; i++) arr[i] = (Math.random() * 256) | 0;
    }
    return (prefix ? prefix + '_' : '') + hexFromBytes(arr);
  }

  function hasNativeCrypto() {
    return !!(global.PaperTodoNative && typeof global.PaperTodoNative.aesGcmEncrypt === 'function');
  }

  async function sha256Bytes(text) {
    if (hasNativeCrypto() && typeof global.PaperTodoNative.sha256Hex === 'function') {
      const hex = String(global.PaperTodoNative.sha256Hex(text || ''));
      const out = new Uint8Array(hex.length / 2);
      for (let i = 0; i < out.length; i++) {
        out[i] = parseInt(hex.substr(i * 2, 2), 16);
      }
      return out;
    }
    const buf = await global.crypto.subtle.digest('SHA-256', te.encode(text || ''));
    return new Uint8Array(buf);
  }

  async function sha256Hex(text) {
    if (hasNativeCrypto() && typeof global.PaperTodoNative.sha256Hex === 'function') {
      return String(global.PaperTodoNative.sha256Hex(text || '')).toLowerCase();
    }
    return hexFromBytes(await sha256Bytes(text));
  }

  async function shortSha256(text) {
    return (await sha256Hex(text)).slice(0, 16);
  }

  async function deriveTopicRoot(roomId, secretKey) {
    const h = await sha256Hex(`${roomId}:${secretKey}`);
    return `${PROTOCOL_PREFIX}/${roomId}_${h.slice(0, 12)}`;
  }

  async function deriveAesKeyMaterial(secretKey) {
    const raw = await sha256Bytes(`${PROTOCOL_PREFIX}-aes:${secretKey}`);
    const b64 = b64FromBytes(raw);
    let webKey = null;
    if (!hasNativeCrypto() && global.crypto && global.crypto.subtle) {
      webKey = await global.crypto.subtle.importKey('raw', raw, { name: 'AES-GCM' }, false, ['encrypt', 'decrypt']);
    }
    return { raw, b64, webKey };
  }

  async function encryptJson(plaintextJson, keyMat) {
    if (hasNativeCrypto()) {
      const resStr = String(global.PaperTodoNative.aesGcmEncrypt(keyMat.b64, plaintextJson));
      return te.encode(resStr);
    }
    const iv = new Uint8Array(12);
    global.crypto.getRandomValues(iv);
    const ctBuf = await global.crypto.subtle.encrypt(
      { name: 'AES-GCM', iv, tagLength: 128 },
      keyMat.webKey,
      te.encode(plaintextJson)
    );
    const env = JSON.stringify({
      v: 1,
      iv: b64FromBytes(iv),
      ct: b64FromBytes(new Uint8Array(ctBuf))
    });
    return te.encode(env);
  }

  async function decryptJson(payloadBytes, keyMat) {
    if (!payloadBytes || payloadBytes.length === 0) return null;
    try {
      const env = JSON.parse(td.decode(payloadBytes));
      if (!env || env.v !== 1 || !env.iv || !env.ct) return null;
      if (hasNativeCrypto()) {
        const plain = global.PaperTodoNative.aesGcmDecrypt(keyMat.b64, env.iv, env.ct);
        return plain ? String(plain) : null;
      }
      const iv = bytesFromB64(env.iv);
      const ct = bytesFromB64(env.ct);
      const plainBuf = await global.crypto.subtle.decrypt(
        { name: 'AES-GCM', iv, tagLength: 128 },
        keyMat.webKey,
        ct
      );
      return td.decode(plainBuf);
    } catch (_) {
      return null;
    }
  }

  function parsePairingCode(raw) {
    const s = String(raw || '').trim();
    if (!s) return null;
    if (s.toLowerCase().startsWith('papertodo-sync://')) {
      try {
        const qIdx = s.indexOf('?');
        const query = qIdx >= 0 ? s.slice(qIdx + 1) : '';
        const params = new URLSearchParams(query);
        const roomId = (params.get('r') || '').trim();
        const secretKey = (params.get('k') || '').trim();
        const brokerUrl = (params.get('b') || DEFAULT_BROKER).trim() || DEFAULT_BROKER;
        if (roomId && secretKey.length >= 16) {
          return { roomId, secretKey, brokerUrl };
        }
      } catch (_) {}
      return null;
    }
    const parts = s.split('|').map(x => x.trim()).filter(Boolean);
    if (parts.length >= 2 && parts[0].length >= 4 && parts[1].length >= 16) {
      return {
        roomId: parts[0],
        secretKey: parts[1],
        brokerUrl: parts[2] || DEFAULT_BROKER
      };
    }
    return null;
  }

  function compareVersion(aHlc, aRev, aBy, bHlc, bRev, bBy) {
    if (aHlc !== bHlc) return aHlc > bHlc ? 1 : -1;
    if (aRev !== bRev) return aRev > bRev ? 1 : -1;
    const sa = String(aBy || '');
    const sb = String(bBy || '');
    if (sa === sb) return 0;
    return sa > sb ? 1 : -1;
  }

  async function computeContentHash(paper) {
    const items = Array.isArray(paper.items) ? paper.items : [];
    let s = `${paper.type || 'note'}\u001f${paper.title || ''}\u001f${paper.tag || ''}\u001f${paper.state || 'active'}\u001f${paper.order || 0}\u001f${paper.pcVisible ? '1' : '0'}\u001f${paper.content || ''}\u001f`;
    for (const it of items) {
      s += `${it.id || ''}:${it.done ? '1' : '0'}:${it.order || 0}:${it.text || ''}\u001e`;
    }
    return await shortSha256(s);
  }

  async function splitPaperToChunks(paper) {
    const fullJson = JSON.stringify(paper);
    const fullBytes = te.encode(fullJson);
    const fullHash = await shortSha256(fullJson);
    const total = Math.max(1, Math.ceil(fullBytes.length / MAX_RAW_CHUNK_BYTES));
    const chunks = [];
    for (let i = 0; i < total; i++) {
      const start = i * MAX_RAW_CHUNK_BYTES;
      const slice = fullBytes.subarray(start, Math.min(fullBytes.length, start + MAX_RAW_CHUNK_BYTES));
      chunks.push({
        sv: 1,
        id: paper.id,
        hlc: paper.hlc,
        rev: paper.rev,
        by: paper.by,
        index: i,
        total,
        hash: fullHash,
        data: b64FromBytes(slice)
      });
    }
    return chunks;
  }

  async function reassembleChunks(orderedChunks) {
    if (!orderedChunks || !orderedChunks.length) return null;
    const total = orderedChunks[0].total;
    const hash = orderedChunks[0].hash;
    if (total <= 0 || orderedChunks.length !== total) return null;
    const parts = [];
    let totalLen = 0;
    for (let i = 0; i < total; i++) {
      const c = orderedChunks[i];
      if (!c || c.index !== i || c.total !== total || c.hash !== hash) return null;
      const bytes = bytesFromB64(c.data || '');
      parts.push(bytes);
      totalLen += bytes.length;
    }
    const merged = new Uint8Array(totalLen);
    let offset = 0;
    for (const p of parts) {
      merged.set(p, offset);
      offset += p.length;
    }
    const json = td.decode(merged);
    if ((await shortSha256(json)) !== hash) return null;
    return JSON.parse(json);
  }

  // Minimal RFC-compliant MQTT 3.1.1 over Browser WebSocket
  class MqttWsClient {
    constructor() {
      this.ws = null;
      this.packetId = 1;
      this.buf = new Uint8Array(0);
      this.pingTimer = null;
      this.onMessage = null;
      this.onClose = null;
      this.connected = false;
    }

    nextId() {
      this.packetId = (this.packetId + 1) & 0xffff;
      if (this.packetId === 0) this.packetId = 1;
      return this.packetId;
    }

    static encodeVarLen(x) {
      const out = [];
      do {
        let b = x % 128;
        x = Math.floor(x / 128);
        if (x > 0) b |= 0x80;
        out.push(b);
      } while (x > 0);
      return out;
    }

    static frame(header, body) {
      const lenBytes = MqttWsClient.encodeVarLen(body.length);
      const pkt = new Uint8Array(1 + lenBytes.length + body.length);
      pkt[0] = header;
      for (let i = 0; i < lenBytes.length; i++) pkt[1 + i] = lenBytes[i];
      pkt.set(body, 1 + lenBytes.length);
      return pkt;
    }

    static writeUtf8(arr, str) {
      const b = te.encode(str);
      arr.push((b.length >> 8) & 0xff, b.length & 0xff);
      for (let i = 0; i < b.length; i++) arr.push(b[i]);
    }

    connect(url, clientId, keepAlive = 30) {
      return new Promise((resolve, reject) => {
        this.disconnect(true);
        let settled = false;
        const timer = setTimeout(() => {
          if (!settled) {
            settled = true;
            this.disconnect(true);
            reject(new Error('连接超时'));
          }
        }, 10000);

        let ws;
        try {
          ws = new WebSocket(url, 'mqtt');
        } catch (err) {
          clearTimeout(timer);
          reject(err);
          return;
        }
        ws.binaryType = 'arraybuffer';
        this.ws = ws;
        this.buf = new Uint8Array(0);

        ws.onopen = () => {
          const body = [];
          MqttWsClient.writeUtf8(body, 'MQTT');
          body.push(0x04, 0x02, (keepAlive >> 8) & 0xff, keepAlive & 0xff);
          MqttWsClient.writeUtf8(body, clientId);
          ws.send(MqttWsClient.frame(0x10, new Uint8Array(body)));
        };

        ws.onmessage = (ev) => {
          const chunk = new Uint8Array(ev.data);
          const next = new Uint8Array(this.buf.length + chunk.length);
          next.set(this.buf, 0);
          next.set(chunk, this.buf.length);
          this.buf = next;

          this._drain((type, flags, bodySlice) => {
            if (type === 2 && !settled) {
              clearTimeout(timer);
              settled = true;
              if (bodySlice.length >= 2 && bodySlice[1] === 0) {
                this.connected = true;
                this.pingTimer = setInterval(() => {
                  if (this.ws && this.ws.readyState === WebSocket.OPEN) {
                    this.ws.send(new Uint8Array([0xc0, 0x00]));
                  }
                }, Math.max(10, keepAlive - 6) * 1000);
                resolve();
              } else {
                this.disconnect(true);
                reject(new Error('MQTT CONNACK 拒绝'));
              }
            } else if (type === 3) {
              this._handlePublish(flags, bodySlice);
            }
          });
        };

        ws.onerror = () => {
          if (!settled) {
            clearTimeout(timer);
            settled = true;
            reject(new Error('WebSocket 连接失败'));
          }
        };

        ws.onclose = () => {
          const wasConnected = this.connected;
          this.connected = false;
          if (this.pingTimer) {
            clearInterval(this.pingTimer);
            this.pingTimer = null;
          }
          if (!settled) {
            clearTimeout(timer);
            settled = true;
            reject(new Error('连接已关闭'));
          } else if (wasConnected && this.onClose) {
            this.onClose();
          }
        };
      });
    }

    _drain(onPacket) {
      let off = 0;
      while (off + 2 <= this.buf.length) {
        const hdr = this.buf[off];
        let mult = 1;
        let remLen = 0;
        let lenBytes = 0;
        let ok = false;
        for (let i = 0; i < 4; i++) {
          if (off + 1 + i >= this.buf.length) break;
          const b = this.buf[off + 1 + i];
          remLen += (b & 0x7f) * mult;
          lenBytes++;
          if ((b & 0x80) === 0) {
            ok = true;
            break;
          }
          mult *= 128;
        }
        if (!ok) break;
        const total = 1 + lenBytes + remLen;
        if (off + total > this.buf.length) break;
        const body = this.buf.subarray(off + 1 + lenBytes, off + total);
        onPacket((hdr & 0xf0) >> 4, hdr & 0x0f, body);
        off += total;
      }
      if (off > 0) {
        this.buf = this.buf.subarray(off);
      }
    }

    _handlePublish(flags, body) {
      if (body.length < 2) return;
      const qos = (flags >> 1) & 0x03;
      const retain = (flags & 0x01) !== 0;
      const topicLen = (body[0] << 8) | body[1];
      let cur = 2;
      if (cur + topicLen > body.length) return;
      const topic = td.decode(body.subarray(cur, cur + topicLen));
      cur += topicLen;
      if (qos > 0) {
        if (cur + 2 > body.length) return;
        const hi = body[cur];
        const lo = body[cur + 1];
        cur += 2;
        if (qos === 1 && this.ws && this.ws.readyState === WebSocket.OPEN) {
          this.ws.send(new Uint8Array([0x40, 0x02, hi, lo]));
        }
      }
      const payload = body.subarray(cur);
      if (this.onMessage) this.onMessage(topic, payload, retain);
    }

    subscribe(topicFilter, qos = 1) {
      if (!this.ws || this.ws.readyState !== WebSocket.OPEN) return;
      const pid = this.nextId();
      const body = [(pid >> 8) & 0xff, pid & 0xff];
      MqttWsClient.writeUtf8(body, topicFilter);
      body.push(qos);
      this.ws.send(MqttWsClient.frame(0x82, new Uint8Array(body)));
    }

    publish(topic, payloadBytes, retain = false, qos = 1) {
      if (!this.ws || this.ws.readyState !== WebSocket.OPEN) return;
      const topicBytes = te.encode(topic);
      const extra = qos > 0 ? 2 : 0;
      const body = new Uint8Array(2 + topicBytes.length + extra + payloadBytes.length);
      body[0] = (topicBytes.length >> 8) & 0xff;
      body[1] = topicBytes.length & 0xff;
      body.set(topicBytes, 2);
      let cur = 2 + topicBytes.length;
      if (qos > 0) {
        const pid = this.nextId();
        body[cur] = (pid >> 8) & 0xff;
        body[cur + 1] = pid & 0xff;
        cur += 2;
      }
      if (payloadBytes.length > 0) body.set(payloadBytes, cur);
      let flags = (qos & 0x03) << 1;
      if (retain) flags |= 1;
      this.ws.send(MqttWsClient.frame(0x30 | flags, body));
    }

    disconnect(silent = false) {
      this.connected = false;
      if (this.pingTimer) {
        clearInterval(this.pingTimer);
        this.pingTimer = null;
      }
      if (this.ws) {
        const old = this.ws;
        this.ws = null;
        if (silent) old.onclose = null;
        try {
          if (old.readyState === WebSocket.OPEN) old.send(new Uint8Array([0xe0, 0x00]));
          old.close();
        } catch (_) {}
      }
    }
  }

  // High-level Mobile CrossSync Engine
  class PaperTodoSyncEngine {
    constructor(callbacks) {
      this.cb = callbacks || {};
      this.mqtt = new MqttWsClient();
      this.config = this._loadConfig();
      this.ledger = this._loadLedger();
      this.keyMat = null;
      this.topicRoot = '';
      this.status = this.config.roomId && this.config.secretKey ? 'connecting' : 'unpaired';
      this.reconnectTimer = null;
      this.backoffMs = 2000;
      this.chunkBuckets = new Map();
      this.logs = [];
      this.pendingDirtyIds = new Set();

      this.mqtt.onMessage = (topic, payload, retain) => {
        this._handleIncoming(topic, payload, retain);
      };
      this.mqtt.onClose = () => {
        if (this.hasPairing()) {
          this._setStatus('reconnecting', '通道断开，准备重连');
          this._scheduleReconnect();
        }
      };
    }

    _loadConfig() {
      const defaults = {
        roomId: '',
        secretKey: '',
        brokerUrl: DEFAULT_BROKER,
        deviceId: randomId('mob'),
        deviceName: '手机端',
        githubRepo: 'Curelove/PaperTodo'
      };
      try {
        const raw = localStorage.getItem('pt_sync_cfg_v1');
        if (raw) {
          const parsed = JSON.parse(raw);
          return Object.assign(defaults, parsed);
        }
      } catch (_) {}
      this._saveConfig(defaults);
      return defaults;
    }

    _saveConfig(cfg) {
      this.config = cfg || this.config;
      try {
        localStorage.setItem('pt_sync_cfg_v1', JSON.stringify(this.config));
      } catch (_) {}
    }

    _loadLedger() {
      const defaults = {
        sv: 1,
        lastHlc: 0,
        tagsHlc: 0,
        tagsBy: '',
        savedTags: ['待发'],
        entries: {}
      };
      try {
        const raw = localStorage.getItem('pt_sync_ledger_v1');
        if (raw) {
          const parsed = JSON.parse(raw);
          return Object.assign(defaults, parsed, {
            entries: parsed.entries || {},
            savedTags: Array.isArray(parsed.savedTags) ? parsed.savedTags : ['待发']
          });
        }
      } catch (_) {}
      return defaults;
    }

    _saveLedger() {
      try {
        localStorage.setItem('pt_sync_ledger_v1', JSON.stringify(this.ledger));
      } catch (_) {}
    }

    hasPairing() {
      return !!(this.config.roomId && this.config.secretKey);
    }

    nextHlc() {
      const now = Date.now();
      this.ledger.lastHlc = Math.max(now, (this.ledger.lastHlc || 0) + 1);
      return this.ledger.lastHlc;
    }

    observeHlc(remoteHlc) {
      if (remoteHlc > (this.ledger.lastHlc || 0)) {
        this.ledger.lastHlc = remoteHlc;
      }
    }

    log(msg) {
      const d = new Date();
      const ts = `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}:${String(d.getSeconds()).padStart(2, '0')}`;
      this.logs.unshift(`[${ts}] ${msg}`);
      if (this.logs.length > 20) this.logs.length = 20;
      if (this.cb.onLog) this.cb.onLog(this.logs);
    }

    _setStatus(status, detail) {
      this.status = status;
      if (this.cb.onStatus) this.cb.onStatus(status, detail || '');
    }

    getActivePapers() {
      return Object.values(this.ledger.entries)
        .filter(e => e && e.state === 'active' && e.snapshot)
        .sort((a, b) => (a.order - b.order) || (b.hlc - a.hlc))
        .map(e => e.snapshot);
    }

    getTrashedPapers() {
      return Object.values(this.ledger.entries)
        .filter(e => e && e.state === 'trashed' && e.snapshot)
        .sort((a, b) => (b.trashedAt || 0) - (a.trashedAt || 0))
        .map(e => e.snapshot);
    }

    getSavedTags() {
      return Array.isArray(this.ledger.savedTags) ? this.ledger.savedTags.slice() : [];
    }

    getPaperById(id) {
      const e = this.ledger.entries[id];
      return e && e.snapshot ? e.snapshot : null;
    }

    async connect() {
      if (this.reconnectTimer) {
        clearTimeout(this.reconnectTimer);
        this.reconnectTimer = null;
      }
      if (!this.hasPairing()) {
        this.mqtt.disconnect(true);
        this._setStatus('unpaired', '未配对');
        return;
      }

      this._setStatus('connecting', '正在连接…');
      this.keyMat = await deriveAesKeyMaterial(this.config.secretKey);
      this.topicRoot = await deriveTopicRoot(this.config.roomId, this.config.secretKey);

      const brokers = this.config.brokerUrl === DEFAULT_BROKER
        ? [DEFAULT_BROKER, FALLBACK_BROKER]
        : [this.config.brokerUrl];

      let ok = false;
      let lastErr = '';
      for (const url of brokers) {
        try {
          const cid = `ptmob_${this.config.deviceId}_${Math.floor(1000 + Math.random() * 8999)}`;
          await this.mqtt.connect(url, cid, 30);
          ok = true;
          break;
        } catch (err) {
          lastErr = err && err.message ? err.message : '连接失败';
        }
      }

      if (!ok) {
        this._setStatus('reconnecting', lastErr);
        this.log(`连接失败：${lastErr}`);
        this._scheduleReconnect();
        return;
      }

      this.backoffMs = 2000;
      this.mqtt.subscribe(`${this.topicRoot}/manifest/+`, 1);
      this.mqtt.subscribe(`${this.topicRoot}/paper/+/+`, 1);
      this.mqtt.subscribe(`${this.topicRoot}/live`, 1);

      this._setStatus('connected', '已实时连接');
      this.log('已连上跨端同步通道');

      this._runTrashGc();
      await this.publishPendingAndManifest();
      await this._publishLive({ op: 'sync_req', dev: this.config.deviceId, ts: Date.now() });
    }

    _scheduleReconnect() {
      if (this.reconnectTimer || !this.hasPairing()) return;
      const delay = this.backoffMs;
      this.backoffMs = Math.min(30000, this.backoffMs * 2);
      this.reconnectTimer = setTimeout(() => {
        this.reconnectTimer = null;
        this.connect();
      }, delay);
    }

    async setPairingFromCode(rawCode) {
      const parsed = parsePairingCode(rawCode);
      if (!parsed) return false;
      this.config.roomId = parsed.roomId;
      this.config.secretKey = parsed.secretKey;
      this.config.brokerUrl = parsed.brokerUrl;
      this._saveConfig();
      this.log('已导入加密配对码，正在同步…');
      await this.connect();
      return true;
    }

    clearPairing() {
      this.config.roomId = '';
      this.config.secretKey = '';
      this._saveConfig();
      if (this.reconnectTimer) {
        clearTimeout(this.reconnectTimer);
        this.reconnectTimer = null;
      }
      this.mqtt.disconnect(true);
      this._setStatus('unpaired', '已解绑');
      this.log('已解除电脑配对');
    }

    updateDeviceName(name) {
      this.config.deviceName = String(name || '').trim() || '手机端';
      this._saveConfig();
    }

    updateGitHubRepo(repo) {
      const cleaned = String(repo || '').trim();
      if (/^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(cleaned)) {
        this.config.githubRepo = cleaned;
        this._saveConfig();
      }
    }

    async savePaperLocalAndSync(paperInput) {
      const existing = this.ledger.entries[paperInput.id];
      const hlc = this.nextHlc();
      const rev = existing ? (existing.rev || 0) + 1 : 1;
      const order = typeof paperInput.order === 'number'
        ? paperInput.order
        : (existing ? existing.order : this.getActivePapers().length);

      const snap = {
        sv: 1,
        id: paperInput.id || randomId('p'),
        type: paperInput.type === 'todo' ? 'todo' : 'note',
        title: String(paperInput.title || ''),
        tag: String(paperInput.tag || '').trim(),
        content: paperInput.type === 'todo' ? '' : String(paperInput.content || ''),
        items: paperInput.type === 'todo'
          ? (Array.isArray(paperInput.items) ? paperInput.items.map((it, idx) => ({
              id: it.id || randomId('i'),
              text: String(it.text || ''),
              done: !!it.done,
              order: idx
            })) : [])
          : [],
        order,
        pcVisible: paperInput.pcVisible !== false,
        state: 'active',
        trashedAt: 0,
        purgedAt: 0,
        hlc,
        rev,
        by: this.config.deviceId
      };

      const hash = await computeContentHash(snap);
      this.ledger.entries[snap.id] = {
        id: snap.id,
        hlc,
        rev,
        by: this.config.deviceId,
        state: 'active',
        trashedAt: 0,
        purgedAt: 0,
        order,
        pcVisible: snap.pcVisible,
        contentHash: hash,
        publishedChunks: existing ? (existing.publishedChunks || 0) : 0,
        snapshot: snap
      };
      if (snap.tag && !this.ledger.savedTags.includes(snap.tag)) {
        this.ledger.savedTags.push(snap.tag);
        this.ledger.tagsHlc = this.nextHlc();
        this.ledger.tagsBy = this.config.deviceId;
      }
      this._saveLedger();
      this.pendingDirtyIds.add(snap.id);
      if (this.cb.onDataChanged) this.cb.onDataChanged();

      if (this.mqtt.connected && this.keyMat) {
        await this._publishPaperAndLive(snap);
        await this._publishManifest();
        this.pendingDirtyIds.delete(snap.id);
      }
      return snap;
    }

    async trashPaper(paperId) {
      const existing = this.ledger.entries[paperId];
      if (!existing || !existing.snapshot) return;
      const now = Date.now();
      const hlc = this.nextHlc();
      const snap = Object.assign({}, existing.snapshot, {
        state: 'trashed',
        trashedAt: now,
        hlc,
        rev: (existing.rev || 0) + 1,
        by: this.config.deviceId
      });
      existing.state = 'trashed';
      existing.trashedAt = now;
      existing.hlc = hlc;
      existing.rev = snap.rev;
      existing.by = this.config.deviceId;
      existing.snapshot = snap;
      existing.contentHash = await computeContentHash(snap);
      this._saveLedger();
      this.pendingDirtyIds.add(paperId);
      if (this.cb.onDataChanged) this.cb.onDataChanged();
      this.log(`已移入回收站：${snap.title || '未命名纸片'}`);

      if (this.mqtt.connected && this.keyMat) {
        await this._publishPaperAndLive(snap);
        await this._publishManifest();
        this.pendingDirtyIds.delete(paperId);
      }
    }

    async restorePaper(paperId) {
      const existing = this.ledger.entries[paperId];
      if (!existing || !existing.snapshot || existing.state !== 'trashed') return;
      const hlc = this.nextHlc();
      const snap = Object.assign({}, existing.snapshot, {
        state: 'active',
        trashedAt: 0,
        pcVisible: true,
        hlc,
        rev: (existing.rev || 0) + 1,
        by: this.config.deviceId
      });
      existing.state = 'active';
      existing.trashedAt = 0;
      existing.pcVisible = true;
      existing.hlc = hlc;
      existing.rev = snap.rev;
      existing.by = this.config.deviceId;
      existing.snapshot = snap;
      existing.contentHash = await computeContentHash(snap);
      this._saveLedger();
      this.pendingDirtyIds.add(paperId);
      if (this.cb.onDataChanged) this.cb.onDataChanged();
      this.log(`已还原纸片：${snap.title || '未命名纸片'}`);

      if (this.mqtt.connected && this.keyMat) {
        await this._publishPaperAndLive(snap);
        await this._publishManifest();
        this.pendingDirtyIds.delete(paperId);
      }
    }

    async purgePaper(paperId) {
      const existing = this.ledger.entries[paperId];
      if (!existing) return;
      const now = Date.now();
      const hlc = this.nextHlc();
      const oldChunks = Math.max(1, existing.publishedChunks || 1);
      const snap = {
        sv: 1,
        id: paperId,
        state: 'purged',
        purgedAt: now,
        hlc,
        rev: (existing.rev || 0) + 1,
        by: this.config.deviceId
      };
      existing.state = 'purged';
      existing.trashedAt = 0;
      existing.purgedAt = now;
      existing.hlc = hlc;
      existing.rev = snap.rev;
      existing.by = this.config.deviceId;
      existing.snapshot = snap;
      existing.contentHash = await computeContentHash(snap);
      this._saveLedger();
      this.pendingDirtyIds.add(paperId);
      if (this.cb.onDataChanged) this.cb.onDataChanged();
      this.log('已彻底清除回收站条目');

      if (this.mqtt.connected && this.keyMat) {
        await this._publishPaperAndLive(snap, oldChunks);
        await this._publishManifest();
        this.pendingDirtyIds.delete(paperId);
      }
    }

    async addSavedTag(tagName) {
      const clean = String(tagName || '').trim().slice(0, 12);
      if (!clean || this.ledger.savedTags.includes(clean)) return;
      this.ledger.savedTags.push(clean);
      this.ledger.tagsHlc = this.nextHlc();
      this.ledger.tagsBy = this.config.deviceId;
      this._saveLedger();
      if (this.cb.onDataChanged) this.cb.onDataChanged();
      if (this.mqtt.connected && this.keyMat) {
        await this._publishLive({
          op: 'tags_updated',
          dev: this.config.deviceId,
          ts: Date.now(),
          tags: this.ledger.savedTags,
          tagsHlc: this.ledger.tagsHlc,
          tagsBy: this.config.deviceId
        });
        await this._publishManifest();
      }
    }

    async forceFullSync() {
      if (!this.hasPairing()) return;
      if (!this.mqtt.connected) {
        await this.connect();
        return;
      }
      await this.publishPendingAndManifest(true);
      await this._publishLive({ op: 'sync_req', dev: this.config.deviceId, ts: Date.now() });
      this.log('已发起全量双向对账');
    }

    async publishPendingAndManifest(forceAll = false) {
      if (!this.mqtt.connected || !this.keyMat) return;
      const entries = Object.values(this.ledger.entries);
      for (const e of entries) {
        if (!e || !e.snapshot) continue;
        if (forceAll || this.pendingDirtyIds.has(e.id)) {
          await this._publishPaperChunksRetained(e.snapshot, 0);
          this.pendingDirtyIds.delete(e.id);
        }
      }
      await this._publishManifest();
    }

    async _publishPaperAndLive(paper, clearUpTo = 0) {
      const count = await this._publishPaperChunksRetained(paper, clearUpTo);
      if (count === 1) {
        await this._publishLive({
          op: 'paper_upsert',
          dev: this.config.deviceId,
          ts: Date.now(),
          paperId: paper.id,
          paper
        });
      } else {
        await this._publishLive({
          op: 'paper_chunks_ready',
          dev: this.config.deviceId,
          ts: Date.now(),
          paperId: paper.id
        });
      }
    }

    async _publishPaperChunksRetained(paper, clearUpTo) {
      const entry = this.ledger.entries[paper.id];
      const prevChunks = entry ? (entry.publishedChunks || 0) : 0;
      const chunks = await splitPaperToChunks(paper);
      for (let i = 0; i < chunks.length; i++) {
        const enc = await encryptJson(JSON.stringify(chunks[i]), this.keyMat);
        this.mqtt.publish(`${this.topicRoot}/paper/${paper.id}/${i}`, enc, true, 1);
        if (chunks.length > 1 && i + 1 < chunks.length) {
          await new Promise(r => setTimeout(r, 35));
        }
      }
      const maxClear = Math.max(prevChunks, clearUpTo || 0);
      for (let stale = chunks.length; stale < maxClear; stale++) {
        this.mqtt.publish(`${this.topicRoot}/paper/${paper.id}/${stale}`, new Uint8Array(0), true, 1);
      }
      if (entry && entry.publishedChunks !== chunks.length) {
        entry.publishedChunks = chunks.length;
        this._saveLedger();
      }
      return chunks.length;
    }

    async _publishManifest() {
      const papers = {};
      for (const [id, e] of Object.entries(this.ledger.entries)) {
        papers[id] = {
          hlc: e.hlc || 0,
          rev: e.rev || 0,
          by: e.by || '',
          state: e.state || 'active',
          order: e.order || 0,
          chunks: Math.max(1, e.publishedChunks || 1),
          hash: e.contentHash || '',
          pcVisible: e.pcVisible !== false
        };
      }
      const manifest = {
        sv: 1,
        dev: this.config.deviceId,
        devName: this.config.deviceName,
        ts: Date.now(),
        tags: this.ledger.savedTags,
        tagsHlc: this.ledger.tagsHlc || 0,
        tagsBy: this.ledger.tagsBy || '',
        papers
      };
      const enc = await encryptJson(JSON.stringify(manifest), this.keyMat);
      this.mqtt.publish(`${this.topicRoot}/manifest/${this.config.deviceId}`, enc, true, 1);
    }

    async _publishLive(msg) {
      if (!this.mqtt.connected || !this.keyMat) return;
      const enc = await encryptJson(JSON.stringify(Object.assign({ sv: 1 }, msg)), this.keyMat);
      this.mqtt.publish(`${this.topicRoot}/live`, enc, false, 1);
    }

    async _handleIncoming(topic, payload) {
      if (!this.keyMat || !payload || !payload.length) return;
      if (!topic.startsWith(this.topicRoot + '/')) return;
      const json = await decryptJson(payload, this.keyMat);
      if (!json) return;
      const sub = topic.slice(this.topicRoot.length + 1);
      let msg;
      try { msg = JSON.parse(json); } catch (_) { return; }
      if (!msg || msg.sv < 1) return;

      if (sub === 'live') {
        if (msg.dev === this.config.deviceId) return;
        await this._handleLive(msg);
      } else if (sub.startsWith('manifest/')) {
        const peer = sub.slice('manifest/'.length);
        if (peer === this.config.deviceId) return;
        await this._handleManifest(msg);
      } else if (sub.startsWith('paper/')) {
        if (msg.by === this.config.deviceId) return;
        await this._handleChunk(msg);
      }
    }

    async _handleLive(msg) {
      if (msg.op === 'paper_upsert' && msg.paper) {
        await this._applyIncomingPaper(msg.paper, '实时');
      } else if (msg.op === 'tags_updated' && Array.isArray(msg.tags)) {
        this._applyIncomingTags(msg.tags, msg.tagsHlc || 0, msg.tagsBy || msg.dev || '');
      } else if (msg.op === 'sync_req') {
        await this._publishManifest();
      } else if (msg.op === 'need_papers' && Array.isArray(msg.paperIds)) {
        for (const id of msg.paperIds) {
          const e = this.ledger.entries[id];
          if (e && e.snapshot) {
            await this._publishPaperAndLive(e.snapshot);
          }
        }
      }
    }

    async _handleManifest(manifest) {
      if (Array.isArray(manifest.tags) && (manifest.tagsHlc || 0) > 0) {
        this._applyIncomingTags(manifest.tags, manifest.tagsHlc, manifest.tagsBy || manifest.dev || '');
      }
      const remotePapers = manifest.papers || {};
      const needIds = [];
      const pushSnaps = [];

      for (const [id, rMeta] of Object.entries(remotePapers)) {
        this.observeHlc(rMeta.hlc || 0);
        const loc = this.ledger.entries[id];
        if (!loc || compareVersion(rMeta.hlc || 0, rMeta.rev || 0, rMeta.by, loc.hlc || 0, loc.rev || 0, loc.by) > 0) {
          needIds.push(id);
        }
      }
      for (const [id, loc] of Object.entries(this.ledger.entries)) {
        if (!loc || !loc.snapshot) continue;
        const rMeta = remotePapers[id];
        if (!rMeta || compareVersion(loc.hlc || 0, loc.rev || 0, loc.by, rMeta.hlc || 0, rMeta.rev || 0, rMeta.by) > 0) {
          pushSnaps.push(loc.snapshot);
        }
      }

      if (needIds.length > 0) {
        await this._publishLive({ op: 'need_papers', dev: this.config.deviceId, ts: Date.now(), paperIds: needIds });
      }
      for (const snap of pushSnaps) {
        await this._publishPaperAndLive(snap);
      }
    }

    async _handleChunk(chunk) {
      if (!chunk.id || chunk.total <= 0 || chunk.index < 0 || chunk.index >= chunk.total) return;
      if (chunk.total === 1) {
        const paper = await reassembleChunks([chunk]);
        if (paper) await this._applyIncomingPaper(paper, '同步');
        return;
      }
      const key = `${chunk.id}|${chunk.hlc}|${chunk.rev}|${chunk.hash}`;
      let bucket = this.chunkBuckets.get(key);
      if (!bucket) {
        bucket = new Map();
        this.chunkBuckets.set(key, bucket);
      }
      bucket.set(chunk.index, chunk);
      if (bucket.size === chunk.total) {
        const ordered = [];
        for (let i = 0; i < chunk.total; i++) ordered.push(bucket.get(i));
        const paper = await reassembleChunks(ordered);
        this.chunkBuckets.delete(key);
        if (paper) await this._applyIncomingPaper(paper, '分片');
      }
    }

    async _applyIncomingPaper(incoming, label) {
      if (!incoming || !incoming.id) return;
      this.observeHlc(incoming.hlc || 0);
      const cur = this.ledger.entries[incoming.id];
      if (cur && compareVersion(incoming.hlc || 0, incoming.rev || 0, incoming.by, cur.hlc || 0, cur.rev || 0, cur.by) <= 0) {
        return; // Strictly reject stale / duplicate versions
      }
      const state = incoming.state === 'trashed' || incoming.state === 'purged' ? incoming.state : 'active';
      incoming.state = state;
      const hash = await computeContentHash(incoming);
      this.ledger.entries[incoming.id] = {
        id: incoming.id,
        hlc: incoming.hlc || 0,
        rev: incoming.rev || 1,
        by: incoming.by || '',
        state,
        trashedAt: incoming.trashedAt || 0,
        purgedAt: incoming.purgedAt || 0,
        order: incoming.order || 0,
        pcVisible: incoming.pcVisible !== false,
        contentHash: hash,
        publishedChunks: cur ? (cur.publishedChunks || 1) : 1,
        snapshot: incoming
      };
      if (incoming.tag && !this.ledger.savedTags.includes(incoming.tag)) {
        this.ledger.savedTags.push(incoming.tag);
      }
      this._saveLedger();
      this.log(`收到电脑更新（${label}）：${incoming.title || '未命名纸片'}`);
      if (this.cb.onDataChanged) this.cb.onDataChanged(incoming.id);
    }

    _applyIncomingTags(tags, hlc, by) {
      this.observeHlc(hlc);
      if (hlc > (this.ledger.tagsHlc || 0) ||
          (hlc === this.ledger.tagsHlc && String(by) > String(this.ledger.tagsBy || ''))) {
        this.ledger.savedTags = Array.from(new Set(tags.map(t => String(t || '').trim()).filter(Boolean)));
        this.ledger.tagsHlc = hlc;
        this.ledger.tagsBy = by;
        this._saveLedger();
        if (this.cb.onDataChanged) this.cb.onDataChanged();
      }
    }

    _runTrashGc() {
      const now = Date.now();
      let changed = false;
      for (const [id, e] of Object.entries(this.ledger.entries)) {
        if (e.state === 'trashed' && e.trashedAt > 0 && now - e.trashedAt >= TRASH_RETENTION_MS) {
          const hlc = this.nextHlc();
          e.state = 'purged';
          e.purgedAt = now;
          e.hlc = hlc;
          e.rev = (e.rev || 0) + 1;
          e.by = this.config.deviceId;
          e.snapshot = { sv: 1, id, state: 'purged', purgedAt: now, hlc, rev: e.rev, by: this.config.deviceId };
          changed = true;
        } else if (e.state === 'purged' && e.purgedAt > 0 && now - e.purgedAt >= PURGED_RETENTION_MS) {
          delete this.ledger.entries[id];
          changed = true;
        }
      }
      if (changed) this._saveLedger();
    }
  }

  global.PaperTodoSync = {
    PaperTodoSyncEngine,
    parsePairingCode,
    randomId,
    deriveTopicRoot,
    deriveAesKeyMaterial,
    encryptJson,
    decryptJson,
    splitPaperToChunks,
    reassembleChunks,
    compareVersion
  };
})(window);
