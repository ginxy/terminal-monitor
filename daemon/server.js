'use strict';

const crypto = require('crypto');
const fs = require('fs');
const net = require('net');
const os = require('os');
const path = require('path');
const { execFileSync, spawnSync } = require('child_process');

const pty = require('node-pty');
const { Terminal } = require('@xterm/headless');
const { SerializeAddon } = require('@xterm/addon-serialize');

const PIPE_PATH = '\\\\.\\pipe\\terminal-monitor-v1';
const ROOT_DIR = path.resolve(__dirname, '..');
const LOG_DIR = path.join(ROOT_DIR, 'logs');
const LOG_FILE = path.join(LOG_DIR, 'daemon.log');
const MAX_LOG_BYTES = 2 * 1024 * 1024;

// Binary frame types (after JSON attach handshake)
const FRAME_DATA = 0x01;   // S->C: VT output bytes | C->S: VT stdin bytes
const FRAME_EXIT = 0x02;   // S->C: JSON { exitCode } | C->S: RESIZE (uint16 LE cols, uint16 LE rows)
const FRAME_RESIZE = 0x02; // C->S alias
const FRAME_DETACH = 0x03; // Bidirectional detach

fs.mkdirSync(LOG_DIR, { recursive: true });

function log(level, message, err) {
  try {
    if (fs.existsSync(LOG_FILE)) {
      const st = fs.statSync(LOG_FILE);
      if (st.size > MAX_LOG_BYTES) {
        const backup = LOG_FILE + '.old';
        try { fs.unlinkSync(backup); } catch (_) {}
        fs.renameSync(LOG_FILE, backup);
      }
    }
    const ts = new Date().toISOString();
    let line = `[${ts}] [${level}] ${message}`;
    if (err) {
      line += ` | ${err.stack || err.message || String(err)}`;
    }
    fs.appendFileSync(LOG_FILE, line + '\n', 'utf8');
  } catch (_) {
    // Never crash on logging failure
  }
}

process.on('uncaughtException', (err) => {
  log('ERROR', 'uncaughtException', err);
});

process.on('unhandledRejection', (reason) => {
  log('ERROR', 'unhandledRejection', reason instanceof Error ? reason : new Error(String(reason)));
});

function encodeFrame(type, payloadBuf) {
  const payload = Buffer.isBuffer(payloadBuf) ? payloadBuf : Buffer.from(payloadBuf || '', 'utf8');
  const frame = Buffer.allocUnsafe(5 + payload.length);
  frame[0] = type;
  frame.writeUInt32LE(payload.length, 1);
  if (payload.length > 0) {
    payload.copy(frame, 5);
  }
  return frame;
}

function safeWrite(socket, buf) {
  if (!socket || socket.destroyed || !socket.writable) return false;
  try {
    socket.write(buf);
    return true;
  } catch (err) {
    log('WARN', 'Socket write error', err);
    return false;
  }
}

function sendJsonLine(socket, obj, closeAfter = true) {
  const line = JSON.stringify(obj) + '\n';
  if (closeAfter) {
    try {
      if (!socket.destroyed) socket.end(line, 'utf8');
    } catch (_) {}
  } else {
    safeWrite(socket, Buffer.from(line, 'utf8'));
  }
}

function checkExistingDaemon() {
  return new Promise((resolve) => {
    const client = net.connect(PIPE_PATH);
    let settled = false;
    let buf = '';
    const finish = (running) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      try { client.destroy(); } catch (_) {}
      resolve(running);
    };
    const timer = setTimeout(() => finish(false), 500);
    client.on('connect', () => {
      client.write(JSON.stringify({ op: 'ping' }) + '\n');
    });
    client.on('data', (chunk) => {
      buf += chunk.toString('utf8');
      const idx = buf.indexOf('\n');
      if (idx !== -1) {
        try {
          const resp = JSON.parse(buf.slice(0, idx));
          finish(Boolean(resp && resp.ok));
        } catch (_) {
          finish(false);
        }
      }
    });
    client.on('error', () => finish(false));
    client.on('close', () => finish(false));
  });
}

function findExecutableOnPath(exeName) {
  const pathEnv = process.env.PATH || '';
  for (const dir of pathEnv.split(';')) {
    if (!dir) continue;
    const candidate = path.join(dir.trim(), exeName);
    try {
      if (fs.existsSync(candidate)) return candidate;
    } catch (_) {}
  }
  return null;
}

function listWslDistros() {
  const wslExe = 'C:\\Windows\\System32\\wsl.exe';
  if (!fs.existsSync(wslExe)) return [];
  try {
    const res = spawnSync(wslExe, ['-l', '-q'], {
      windowsHide: true,
      timeout: 3000,
    });
    if (res.status !== 0 || !res.stdout) return [];
    const text = res.stdout.toString('utf16le').replace(/^\uFEFF/, '');
    return text
      .split(/\r?\n/)
      .map((s) => s.replace(/\0/g, '').trim())
      .filter((s) => s.length > 0);
  } catch (err) {
    log('WARN', 'Failed checking WSL distros', err);
    return [];
  }
}

function resolveShell(shellKind, cwd) {
  const kind = (shellKind || 'git-bash').toLowerCase();
  if (kind === 'git-bash' || kind === 'gitbash' || kind === 'bash') {
    const candidates = [
      'C:\\Program Files\\Git\\bin\\bash.exe',
      'C:\\Program Files\\Git\\usr\\bin\\bash.exe',
      'C:\\Program Files (x86)\\Git\\bin\\bash.exe',
    ];
    const exe = candidates.find((p) => fs.existsSync(p)) || findExecutableOnPath('bash.exe');
    if (!exe) {
      return { error: 'Git Bash executable not found under C:\\Program Files\\Git.' };
    }
    return {
      shell: 'git-bash',
      exe,
      args: ['--login', '-i'],
      extraEnv: {
        CHERE_INVOKING: '1',
        MSYSTEM: 'MINGW64',
        MSYS2_PATH_TYPE: 'inherit',
      },
    };
  }

  if (kind === 'powershell' || kind === 'pwsh' || kind === 'ps') {
    const pwsh = findExecutableOnPath('pwsh.exe');
    const winPs = 'C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe';
    const exe = pwsh || (fs.existsSync(winPs) ? winPs : findExecutableOnPath('powershell.exe'));
    if (!exe) {
      return { error: 'PowerShell executable not found.' };
    }
    return {
      shell: 'powershell',
      exe,
      args: ['-NoLogo'],
      extraEnv: {},
    };
  }

  if (kind === 'wsl' || kind === 'wsl-bash') {
    const distros = listWslDistros();
    if (distros.length === 0) {
      return {
        error: "No WSL Linux distribution is installed yet. Run 'wsl --install Ubuntu-24.04' first.",
      };
    }
    return {
      shell: 'wsl',
      exe: 'C:\\Windows\\System32\\wsl.exe',
      args: ['--cd', cwd],
      extraEnv: {},
    };
  }

  return { error: `Unsupported shell type: ${shellKind}` };
}

function killProcessTree(pid) {
  if (!pid || pid <= 0) return;
  try {
    execFileSync('C:\\Windows\\System32\\taskkill.exe', ['/PID', String(pid), '/T', '/F'], {
      windowsHide: true,
      stdio: 'ignore',
      timeout: 5000,
    });
  } catch (_) {
    // Process may have already exited
  }
}

const sessions = new Map();
const shellCounters = { 'git-bash': 0, powershell: 0, wsl: 0 };

function updateModeSpy(session, chunk) {
  if (chunk.indexOf('\x1bc') !== -1) {
    session.sgrMouse = false;
    session.cursorHidden = false;
  }
  const re = /\x1b\[\?([0-9;]+)([hl])/g;
  let match;
  while ((match = re.exec(chunk)) !== null) {
    const enabled = match[2] === 'h';
    const codes = match[1].split(';');
    for (const code of codes) {
      if (code === '1006') {
        session.sgrMouse = enabled;
      } else if (code === '25') {
        session.cursorHidden = !enabled;
      }
    }
  }
}

function summarizeSession(s) {
  return {
    id: s.id,
    name: s.name,
    shell: s.shell,
    cwd: s.cwd,
    pid: s.pid,
    status: s.status,
    exitCode: s.exitCode,
    createdAt: s.createdAt,
    exitedAt: s.exitedAt,
    lastActivityAt: s.lastActivityAt,
    attachedCount: s.clients.size,
    cols: s.cols,
    rows: s.rows,
    windowTitle: `[PTerm] ${s.name} (${s.id})`,
  };
}

function findSession(idOrName) {
  if (!idOrName) return null;
  if (sessions.has(idOrName)) return sessions.get(idOrName);
  const needle = String(idOrName).toLowerCase();
  for (const s of sessions.values()) {
    if (s.id.toLowerCase().startsWith(needle)) return s;
  }
  for (const s of sessions.values()) {
    if (s.name.toLowerCase() === needle) return s;
  }
  return null;
}

const PROTECTED_VOLATILE = new Set([
  'username', 'userprofile', 'home', 'homedrive', 'homepath',
  'appdata', 'localappdata', 'temp', 'tmp',
  'computername', 'logonserver', 'sessionname', 'userdomain',
]);

let _regEnvCache = { ts: 0, hklm: null, hkcu: null };

function queryRegistryEnv(keyPath) {
  const vars = new Map();
  try {
    const res = spawnSync('C:\\Windows\\System32\\reg.exe', ['query', keyPath], {
      windowsHide: true,
      encoding: 'utf8',
      timeout: 2500,
    });
    if (res.status !== 0 || !res.stdout) return vars;
    const lines = res.stdout.split(/\r?\n/);
    const re = /^\s{4}(.+?)\s{4}REG_(?:EXPAND_)?SZ\s{4}(.*)$/;
    for (const line of lines) {
      const m = re.exec(line);
      if (!m) continue;
      const name = m[1].trim();
      const value = m[2];
      if (!name) continue;
      vars.set(name.toLowerCase(), { name, value });
    }
  } catch (err) {
    log('WARN', `Failed reading registry env ${keyPath}`, err);
  }
  return vars;
}

function getCachedRegistryEnvs() {
  const now = Date.now();
  if (_regEnvCache.hklm && _regEnvCache.hkcu && now - _regEnvCache.ts < 3000) {
    return _regEnvCache;
  }
  const hklm = queryRegistryEnv('HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Environment');
  const hkcu = queryRegistryEnv('HKCU\\Environment');
  _regEnvCache = { ts: now, hklm, hkcu };
  return _regEnvCache;
}

function expandWindowsVars(raw, envMap) {
  if (!raw || raw.indexOf('%') === -1) return raw;
  let result = raw;
  for (let pass = 0; pass < 2; pass++) {
    const next = result.replace(/%([^%]+)%/g, (full, varName) => {
      const entry = envMap.get(String(varName).toLowerCase());
      return entry && typeof entry.value === 'string' ? entry.value : full;
    });
    if (next === result) break;
    result = next;
  }
  return result;
}

function buildFreshSessionEnv(extraEnv) {
  const map = new Map();
  let procPath = '';

  for (const [k, v] of Object.entries(process.env)) {
    if (v === undefined) continue;
    const lk = k.toLowerCase();
    if (lk === 'path') {
      procPath = v;
      continue;
    }
    map.set(lk, { key: k, value: String(v) });
  }

  const { hklm, hkcu } = getCachedRegistryEnvs();

  let machinePath = '';
  for (const [lk, item] of hklm.entries()) {
    if (lk === 'path') {
      machinePath = item.value;
      continue;
    }
    if (PROTECTED_VOLATILE.has(lk)) continue;
    map.set(lk, { key: item.name, value: item.value });
  }

  let userPath = '';
  for (const [lk, item] of hkcu.entries()) {
    if (lk === 'path') {
      userPath = item.value;
      continue;
    }
    map.set(lk, { key: item.name, value: item.value });
  }

  // Expand %VAR% references across environment values
  for (const [lk, item] of map.entries()) {
    if (item.value.indexOf('%') !== -1) {
      map.set(lk, { key: item.key, value: expandWindowsVars(item.value, map) });
    }
  }

  const expandedMachinePath = expandWindowsVars(machinePath, map);
  const expandedUserPath = expandWindowsVars(userPath, map);
  const homeDir = os.homedir();
  const extraDirs = [
    path.join(homeDir, '.elan', 'bin'),
    path.join(homeDir, '.local', 'bin'),
    path.join(homeDir, '.cargo', 'bin'),
    path.join(homeDir, 'AppData', 'Roaming', 'npm'),
    path.join(ROOT_DIR, 'bin'),
  ].filter((d) => {
    try { return fs.existsSync(d); } catch (_) { return false; }
  });

  const rawSegments = [
    ...expandedMachinePath.split(';'),
    ...expandedUserPath.split(';'),
    ...procPath.split(';'),
    ...extraDirs,
  ];

  const tmpDirLower = path.resolve(os.tmpdir()).toLowerCase();
  const seen = new Set();
  const mergedPath = [];

  for (const seg of rawSegments) {
    const cleaned = seg.trim().replace(/^"+|"+$/g, '').trim();
    if (!cleaned) continue;
    const norm = cleaned.replace(/[\\/]+$/, '').toLowerCase();
    if (!norm || seen.has(norm)) continue;

    // Prune dead ephemeral Temp directories so PATH stays clean and under legacy Win32/MSYS limits
    const isTempEntry = norm.includes('\\appdata\\local\\temp\\') || norm.startsWith(tmpDirLower + '\\');
    if (isTempEntry) {
      try {
        if (!fs.existsSync(cleaned)) continue;
      } catch (_) {
        continue;
      }
    }

    seen.add(norm);
    mergedPath.push(cleaned);
  }

  const outEnv = {};
  for (const [, item] of map.entries()) {
    outEnv[item.key] = item.value;
  }
  // Strictly one PATH key so Win32/MSYS never sees duplicate Path vs PATH entries
  outEnv.PATH = mergedPath.join(';');
  outEnv.TERM = 'xterm-256color';
  outEnv.COLORTERM = 'truecolor';

  if (extraEnv) {
    for (const [k, v] of Object.entries(extraEnv)) {
      if (v !== undefined) outEnv[k] = String(v);
    }
  }

  return outEnv;
}

function createSession(req) {
  const rawCwd = req.cwd && String(req.cwd).trim() ? String(req.cwd).trim() : os.homedir();
  let resolvedCwd = path.resolve(rawCwd);
  if (!fs.existsSync(resolvedCwd) || !fs.statSync(resolvedCwd).isDirectory()) {
    resolvedCwd = os.homedir();
  }

  const shellSpec = resolveShell(req.shell || 'git-bash', resolvedCwd);
  if (shellSpec.error) {
    return { ok: false, error: shellSpec.error };
  }

  const cols = Number.isInteger(req.cols) && req.cols >= 10 ? req.cols : 120;
  const rows = Number.isInteger(req.rows) && req.rows >= 3 ? req.rows : 32;
  const id = crypto.randomBytes(4).toString('hex');

  shellCounters[shellSpec.shell] = (shellCounters[shellSpec.shell] || 0) + 1;
  const defaultName = `${shellSpec.shell}-${shellCounters[shellSpec.shell]}`;
  const name = req.name && String(req.name).trim() ? String(req.name).trim() : defaultName;

  const env = buildFreshSessionEnv({
    PTERM_SESSION_ID: id,
    ...shellSpec.extraEnv,
  });

  let ptyProc;
  try {
    // Do NOT pass `encoding` option on Windows node-pty
    ptyProc = pty.spawn(shellSpec.exe, shellSpec.args, {
      name: 'xterm-256color',
      cols,
      rows,
      cwd: resolvedCwd,
      env,
      useConpty: true,
      useConptyDll: true,
    });
  } catch (err) {
    log('ERROR', `Failed to spawn PTY for ${shellSpec.shell}`, err);
    return { ok: false, error: `Failed to spawn shell: ${err.message}` };
  }

  const xterm = new Terminal({
    cols,
    rows,
    scrollback: 5000,
    allowProposedApi: true,
  });
  const serializer = new SerializeAddon();
  xterm.loadAddon(serializer);

  const now = Date.now();
  const session = {
    id,
    name,
    shell: shellSpec.shell,
    cwd: resolvedCwd,
    pid: ptyProc.pid,
    status: 'running',
    exitCode: null,
    createdAt: now,
    exitedAt: null,
    lastActivityAt: now,
    cols,
    rows,
    pty: ptyProc,
    xterm,
    serializer,
    clients: new Set(),
    sgrMouse: false,
    cursorHidden: false,
    initialCommandSent: false,
  };

  const initialCommand = req.command || req.initialCommand;

  ptyProc.onData((data) => {
    session.lastActivityAt = Date.now();
    updateModeSpy(session, data);
    session.xterm.write(data);

    if (initialCommand && !session.initialCommandSent) {
      session.initialCommandSent = true;
      setTimeout(() => {
        if (session.status === 'running') {
          try { session.pty.write(String(initialCommand) + '\r'); } catch (_) {}
        }
      }, 150);
    }

    if (session.clients.size > 0) {
      const frame = encodeFrame(FRAME_DATA, Buffer.from(data, 'utf8'));
      for (const client of Array.from(session.clients)) {
        if (!safeWrite(client, frame)) {
          session.clients.delete(client);
        }
      }
    }
  });

  if (initialCommand) {
    setTimeout(() => {
      if (!session.initialCommandSent && session.status === 'running') {
        session.initialCommandSent = true;
        try { session.pty.write(String(initialCommand) + '\r'); } catch (_) {}
      }
    }, 600);
  }

  ptyProc.onExit(({ exitCode }) => {
    session.status = 'exited';
    session.exitCode = typeof exitCode === 'number' ? exitCode : 0;
    session.exitedAt = Date.now();
    session.lastActivityAt = session.exitedAt;
    log('INFO', `Session ${session.id} (${session.name}) exited with code ${session.exitCode}`);

    const exitFrame = encodeFrame(FRAME_EXIT, Buffer.from(JSON.stringify({ exitCode: session.exitCode }), 'utf8'));
    for (const client of Array.from(session.clients)) {
      safeWrite(client, exitFrame);
      try { client.end(); } catch (_) {}
    }
    session.clients.clear();
  });

  sessions.set(id, session);
  log('INFO', `Created session ${id} (${name}) shell=${shellSpec.shell} pid=${ptyProc.pid} cwd=${resolvedCwd}`);
  return { ok: true, session: summarizeSession(session) };
}

function handlePeek(session, requestedLines, socket) {
  const count = Number.isInteger(requestedLines) && requestedLines > 0 ? Math.min(requestedLines, 200) : 15;
  session.xterm.write('', () => {
    try {
      const buf = session.xterm.buffer.active;
      const total = buf.length;
      const lines = [];
      let lastNonEmpty = -1;
      for (let i = total - 1; i >= 0; i--) {
        const line = buf.getLine(i);
        if (!line) continue;
        const txt = line.translateToString(true);
        if (txt.trim().length > 0) {
          lastNonEmpty = i;
          break;
        }
      }
      if (lastNonEmpty >= 0) {
        const start = Math.max(0, lastNonEmpty - count + 1);
        for (let i = start; i <= lastNonEmpty; i++) {
          const line = buf.getLine(i);
          lines.push(line ? line.translateToString(true) : '');
        }
      }
      sendJsonLine(socket, {
        ok: true,
        id: session.id,
        isAlternate: buf.type === 'alternate',
        lines,
      });
    } catch (err) {
      sendJsonLine(socket, { ok: false, error: err.message });
    }
  });
}

function detachClients(session) {
  const detachFrame = encodeFrame(FRAME_DETACH, Buffer.alloc(0));
  for (const client of Array.from(session.clients)) {
    safeWrite(client, detachFrame);
    try { client.end(); } catch (_) {}
  }
  session.clients.clear();
}

function killSession(session) {
  detachClients(session);
  if (session.status === 'running') {
    killProcessTree(session.pid);
    try { session.pty.kill(); } catch (_) {}
  }
  try { session.xterm.dispose(); } catch (_) {}
  sessions.delete(session.id);
  log('INFO', `Killed session ${session.id} (${session.name}) pid=${session.pid}`);
}

function enterAttachMode(socket, session, req, trailingBuf) {
  sendJsonLine(socket, { ok: true, session: summarizeSession(session) }, false);

  let frameBuf = trailingBuf && trailingBuf.length > 0 ? Buffer.from(trailingBuf) : Buffer.alloc(0);

  const processFrames = () => {
    while (frameBuf.length >= 5) {
      const frameType = frameBuf[0];
      const payloadLen = frameBuf.readUInt32LE(1);
      if (payloadLen > 16 * 1024 * 1024) {
        log('WARN', `Client frame too large (${payloadLen}), disconnecting client`);
        socket.destroy();
        return;
      }
      if (frameBuf.length < 5 + payloadLen) break;
      const payload = frameBuf.subarray(5, 5 + payloadLen);
      frameBuf = frameBuf.subarray(5 + payloadLen);

      if (frameType === FRAME_DATA) {
        if (session.status === 'running') {
          try { session.pty.write(payload.toString('utf8')); } catch (_) {}
        }
      } else if (frameType === FRAME_RESIZE) {
        if (payload.length >= 4 && session.status === 'running') {
          const cols = payload.readUInt16LE(0);
          const rows = payload.readUInt16LE(2);
          if (cols >= 10 && rows >= 3 && (cols !== session.cols || rows !== session.rows)) {
            session.cols = cols;
            session.rows = rows;
            try { session.xterm.resize(cols, rows); } catch (_) {}
            try { session.pty.resize(cols, rows); } catch (_) {}
          }
        }
      } else if (frameType === FRAME_DETACH) {
        session.clients.delete(socket);
        try { socket.end(); } catch (_) {}
        return;
      }
    }
  };

  socket.on('data', (chunk) => {
    frameBuf = frameBuf.length === 0 ? chunk : Buffer.concat([frameBuf, chunk]);
    processFrames();
  });

  const cleanupClient = () => {
    session.clients.delete(socket);
  };
  socket.on('close', cleanupClient);
  socket.on('error', cleanupClient);

  // Flush headless xterm buffer, send snapshot + active modes, then sync size
  session.xterm.write('', () => {
    if (socket.destroyed) return;
    try {
      let snap = session.serializer.serialize({ scrollback: 3000 });
      if (session.sgrMouse) snap += '\x1b[?1006h';
      if (session.cursorHidden) snap += '\x1b[?25l';
      snap += `\x1b]0;[PTerm] ${session.name} (${session.id})\x07`;

      safeWrite(socket, encodeFrame(FRAME_DATA, Buffer.from(snap, 'utf8')));
      session.clients.add(socket);

      if (
        session.status === 'running' &&
        Number.isInteger(req.cols) &&
        Number.isInteger(req.rows) &&
        req.cols >= 10 &&
        req.rows >= 3 &&
        (req.cols !== session.cols || req.rows !== session.rows)
      ) {
        session.cols = req.cols;
        session.rows = req.rows;
        try { session.xterm.resize(req.cols, req.rows); } catch (_) {}
        try { session.pty.resize(req.cols, req.rows); } catch (_) {}
      }

      if (session.status === 'exited') {
        const exitFrame = encodeFrame(
          FRAME_EXIT,
          Buffer.from(JSON.stringify({ exitCode: session.exitCode }), 'utf8')
        );
        safeWrite(socket, exitFrame);
        try { socket.end(); } catch (_) {}
      } else {
        processFrames();
      }
    } catch (err) {
      log('ERROR', `Attach snapshot failed for session ${session.id}`, err);
      try { socket.destroy(); } catch (_) {}
    }
  });
}

function handleConnection(socket, server) {
  let initBuf = Buffer.alloc(0);
  let handshakeDone = false;

  const onInitData = (chunk) => {
    if (handshakeDone) return;
    initBuf = initBuf.length === 0 ? chunk : Buffer.concat([initBuf, chunk]);
    const nlIndex = initBuf.indexOf(0x0a); // '\n'
    if (nlIndex === -1) {
      if (initBuf.length > 64 * 1024) {
        sendJsonLine(socket, { ok: false, error: 'Handshake line too large' });
      }
      return;
    }

    handshakeDone = true;
    socket.removeListener('data', onInitData);

    const lineStr = initBuf.subarray(0, nlIndex).toString('utf8').trim();
    const trailing = initBuf.subarray(nlIndex + 1);
    initBuf = Buffer.alloc(0);

    let req;
    try {
      req = JSON.parse(lineStr);
    } catch (_) {
      sendJsonLine(socket, { ok: false, error: 'Invalid JSON request' });
      return;
    }

    const op = req && req.op;
    if (op === 'ping') {
      sendJsonLine(socket, {
        ok: true,
        pid: process.pid,
        sessions: sessions.size,
        wslAvailable: listWslDistros().length > 0,
      });
      return;
    }

    if (op === 'list') {
      const list = Array.from(sessions.values())
        .sort((a, b) => a.createdAt - b.createdAt)
        .map(summarizeSession);
      sendJsonLine(socket, {
        ok: true,
        daemonPid: process.pid,
        sessions: list,
      });
      return;
    }

    if (op === 'create') {
      const res = createSession(req);
      sendJsonLine(socket, res);
      return;
    }

    if (op === 'peek') {
      const session = findSession(req.id);
      if (!session) {
        sendJsonLine(socket, { ok: false, error: 'Session not found' });
        return;
      }
      handlePeek(session, req.lines, socket);
      return;
    }

    if (op === 'rename') {
      const session = findSession(req.id);
      if (!session) {
        sendJsonLine(socket, { ok: false, error: 'Session not found' });
        return;
      }
      const newName = req.name && String(req.name).trim();
      if (!newName) {
        sendJsonLine(socket, { ok: false, error: 'Name cannot be empty' });
        return;
      }
      session.name = newName;
      const osc = `\x1b]0;[PTerm] ${session.name} (${session.id})\x07`;
      const frame = encodeFrame(FRAME_DATA, Buffer.from(osc, 'utf8'));
      for (const client of Array.from(session.clients)) {
        safeWrite(client, frame);
      }
      sendJsonLine(socket, { ok: true, session: summarizeSession(session) });
      return;
    }

    if (op === 'detach_clients') {
      const session = findSession(req.id);
      if (!session) {
        sendJsonLine(socket, { ok: false, error: 'Session not found' });
        return;
      }
      detachClients(session);
      sendJsonLine(socket, { ok: true });
      return;
    }

    if (op === 'kill') {
      const session = findSession(req.id);
      if (!session) {
        sendJsonLine(socket, { ok: false, error: 'Session not found' });
        return;
      }
      killSession(session);
      sendJsonLine(socket, { ok: true });
      return;
    }

    if (op === 'clear_exited') {
      let removed = 0;
      for (const [id, s] of Array.from(sessions.entries())) {
        if (s.status === 'exited') {
          try { s.xterm.dispose(); } catch (_) {}
          sessions.delete(id);
          removed++;
        }
      }
      sendJsonLine(socket, { ok: true, removed });
      return;
    }

    if (op === 'shutdown_all') {
      log('INFO', 'Received shutdown_all request');
      for (const s of Array.from(sessions.values())) {
        killSession(s);
      }
      sendJsonLine(socket, { ok: true });
      setTimeout(() => {
        try { server.close(); } catch (_) {}
        process.exit(0);
      }, 150);
      return;
    }

    if (op === 'attach') {
      const session = findSession(req.id);
      if (!session) {
        sendJsonLine(socket, { ok: false, error: `Session '${req.id}' not found` });
        return;
      }
      enterAttachMode(socket, session, req, trailing);
      return;
    }

    sendJsonLine(socket, { ok: false, error: `Unknown op: ${op}` });
  };

  socket.on('data', onInitData);
  socket.on('error', () => {});
}

async function main() {
  const alreadyRunning = await checkExistingDaemon();
  if (alreadyRunning) {
    process.exit(0);
  }

  const server = net.createServer((socket) => handleConnection(socket, server));
  server.on('error', (err) => {
    log('ERROR', 'Named pipe server error', err);
    process.exit(1);
  });

  server.listen(PIPE_PATH, () => {
    log('INFO', `Terminal Monitor daemon listening on ${PIPE_PATH} (PID ${process.pid})`);
  });
}

main();
