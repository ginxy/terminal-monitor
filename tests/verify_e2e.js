'use strict';

const assert = require('assert');
const fs = require('fs');
const net = require('net');
const path = require('path');
const { execFileSync, spawn, spawnSync } = require('child_process');

const PIPE_PATH = '\\\\.\\pipe\\terminal-monitor-v1';
const ROOT_DIR = path.resolve(__dirname, '..');
const PTERM_EXE = path.join(ROOT_DIR, 'bin', 'pterm.exe');
const SERVER_JS = path.join(ROOT_DIR, 'daemon', 'server.js');

const FRAME_DATA = 0x01;
const FRAME_EXIT = 0x02;
const FRAME_DETACH = 0x03;

function sleep(ms) {
  return new Promise((r) => setTimeout(r, ms));
}

function sendControl(payload, timeoutMs = 6000) {
  return new Promise((resolve, reject) => {
    const socket = net.connect(PIPE_PATH);
    let buf = '';
    let settled = false;
    const timer = setTimeout(() => {
      if (!settled) {
        settled = true;
        socket.destroy();
        reject(new Error(`Timeout waiting for response to ${payload.op}`));
      }
    }, timeoutMs);

    socket.on('connect', () => {
      socket.write(JSON.stringify(payload) + '\n');
    });
    socket.on('data', (chunk) => {
      buf += chunk.toString('utf8');
      const nl = buf.indexOf('\n');
      if (nl !== -1 && !settled) {
        settled = true;
        clearTimeout(timer);
        socket.end();
        try {
          resolve(JSON.parse(buf.slice(0, nl)));
        } catch (err) {
          reject(err);
        }
      }
    });
    socket.on('error', (err) => {
      if (!settled) {
        settled = true;
        clearTimeout(timer);
        reject(err);
      }
    });
  });
}

function encodeFrame(type, payloadBuf) {
  const payload = Buffer.isBuffer(payloadBuf) ? payloadBuf : Buffer.from(payloadBuf || '', 'utf8');
  const frame = Buffer.allocUnsafe(5 + payload.length);
  frame[0] = type;
  frame.writeUInt32LE(payload.length, 1);
  if (payload.length > 0) payload.copy(frame, 5);
  return frame;
}

function attachClient(id, cols = 120, rows = 32) {
  return new Promise((resolve, reject) => {
    const socket = net.connect(PIPE_PATH);
    let handshakeDone = false;
    let initBuf = Buffer.alloc(0);
    let frameBuf = Buffer.alloc(0);
    const dataListeners = [];
    let output = '';

    const clientObj = {
      socket,
      getOutput: () => output,
      sendInput: (str) => socket.write(encodeFrame(FRAME_DATA, Buffer.from(str, 'utf8'))),
      onData: (fn) => dataListeners.push(fn),
      destroyAbruptly: () => socket.destroy(),
      waitFor: (regexOrStr, timeoutMs = 10000) => new Promise((res, rej) => {
        const matches = () =>
          typeof regexOrStr === 'string'
            ? output.includes(regexOrStr)
            : regexOrStr.test(output);
        if (matches()) return res(output);
        const timer = setTimeout(() => rej(new Error(`Timed out waiting for ${regexOrStr}. Got:\n${output.slice(-600)}`)), timeoutMs);
        dataListeners.push(() => {
          if (matches()) {
            clearTimeout(timer);
            res(output);
          }
        });
      }),
    };

    const processFrames = () => {
      while (frameBuf.length >= 5) {
        const type = frameBuf[0];
        const len = frameBuf.readUInt32LE(1);
        if (frameBuf.length < 5 + len) break;
        const payload = frameBuf.subarray(5, 5 + len);
        frameBuf = frameBuf.subarray(5 + len);
        if (type === FRAME_DATA) {
          const text = payload.toString('utf8');
          output += text;
          for (const fn of dataListeners) fn(text);
        } else if (type === FRAME_EXIT || type === FRAME_DETACH) {
          socket.end();
        }
      }
    };

    socket.on('connect', () => {
      socket.write(JSON.stringify({ op: 'attach', id, cols, rows }) + '\n');
    });

    socket.on('data', (chunk) => {
      if (!handshakeDone) {
        initBuf = Buffer.concat([initBuf, chunk]);
        const nl = initBuf.indexOf(0x0a);
        if (nl === -1) return;
        handshakeDone = true;
        const line = initBuf.subarray(0, nl).toString('utf8').trim();
        const rest = initBuf.subarray(nl + 1);
        initBuf = Buffer.alloc(0);
        try {
          const resp = JSON.parse(line);
          if (!resp.ok) return reject(new Error(resp.error || 'Attach failed'));
          if (rest.length > 0) {
            frameBuf = rest;
            processFrames();
          }
          resolve(clientObj);
        } catch (err) {
          reject(err);
        }
      } else {
        frameBuf = Buffer.concat([frameBuf, chunk]);
        processFrames();
      }
    });

    socket.on('error', (err) => {
      if (!handshakeDone) reject(err);
    });
  });
}

function isPidAlive(pid) {
  try {
    const out = execFileSync('tasklist.exe', ['/FI', `PID eq ${pid}`, '/NH'], {
      windowsHide: true,
      encoding: 'utf8',
    });
    return out.includes(String(pid));
  } catch (_) {
    return false;
  }
}

function stripAnsi(s) {
  return s
    .replace(/\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)/g, '')
    .replace(/\x1b\[[0-9;?]*[ -/]*[@-~]/g, '');
}

async function run() {
  const createdIds = [];
  let passed = 0;

  try {
    // Test 1: Daemon boot via pterm.exe list & single-instance guard
    console.log('[1/9] Testing daemon auto-start via pterm.exe list & single-instance guard...');
    const listCli = spawnSync(PTERM_EXE, ['list'], { encoding: 'utf8', windowsHide: true, timeout: 10000 });
    assert.strictEqual(listCli.status, 0, `pterm.exe list failed: ${listCli.stderr}`);
    const ping = await sendControl({ op: 'ping' });
    assert.strictEqual(ping.ok, true, 'Daemon ping failed');
    const secondDaemon = spawnSync(process.execPath, [SERVER_JS], { encoding: 'utf8', windowsHide: true, timeout: 5000 });
    assert.strictEqual(secondDaemon.status, 0, `Second daemon instance did not exit 0: status=${secondDaemon.status}`);
    passed++;
    console.log(`      PASS (daemon PID=${ping.pid})`);

    // Test 2 & 3: Git Bash CWD preservation + mid-task detach & reattach survival
    console.log('[2/9] Testing Git Bash default & CHERE_INVOKING=1 CWD preservation...');
    const gbResp = await sendControl({
      op: 'create',
      shell: 'git-bash',
      name: 'e2e-gitbash',
      cwd: ROOT_DIR,
    });
    assert.strictEqual(gbResp.ok, true, `Create git-bash failed: ${gbResp.error}`);
    const gbId = gbResp.session.id;
    createdIds.push(gbId);

    const nodeMsys = ('/' + process.execPath[0] + process.execPath.slice(2).replace(/\\/g, '/'));
    const client1 = await attachClient(gbId);
    await sleep(600);
    client1.sendInput(
      `pwd && "${nodeMsys}" -e "let i=0; console.log('TICK_'+i++); const t=setInterval(()=>{console.log('TICK_'+i++); if(i>=12)clearInterval(t);},400);"\r`
    );
    await client1.waitFor('TICK_2', 12000);
    const clean1 = stripAnsi(client1.getOutput());
    const expectedMsysCwd = ('/' + ROOT_DIR[0] + ROOT_DIR.slice(2).replace(/\\/g, '/')).toLowerCase();
    assert.ok(
      clean1.toLowerCase().includes(expectedMsysCwd),
      `Expected Git Bash pwd to preserve CWD ${expectedMsysCwd}. Got:\n${clean1}`
    );
    passed++;
    console.log('      PASS (CWD preserved in Git Bash)');

    console.log('[3/9] Testing abrupt disconnect & reattach survival...');
    client1.destroyAbruptly();
    await sleep(1500);

    const client2 = await attachClient(gbId);
    // Initial serialized snapshot should already contain TICK_0..TICK_2
    await client2.waitFor('TICK_2', 5000);
    const snapClean = stripAnsi(client2.getOutput());
    assert.ok(snapClean.includes('TICK_0') && snapClean.includes('TICK_1') && snapClean.includes('TICK_2'),
      `Reattach snapshot missing historical ticks. Got:\n${snapClean}`);
    // Live stream must still deliver later ticks (TICK_5+)
    await client2.waitFor(/TICK_([5-9]|1[01])/, 10000);
    client2.destroyAbruptly();
    passed++;
    console.log('      PASS (History restored from @xterm/headless & live process survived detach)');

    // Test 4: Peek preview API
    console.log('[4/9] Testing peek preview API...');
    const peek = await sendControl({ op: 'peek', id: gbId, lines: 20 });
    assert.strictEqual(peek.ok, true, `Peek failed: ${peek.error}`);
    const peekJoined = peek.lines.join('\n');
    assert.ok(peekJoined.includes('TICK_'), `Peek lines did not include TICK_ output: ${peekJoined}`);
    passed++;
    console.log(`      PASS (peek returned ${peek.lines.length} lines)`);

    // Test 5: PowerShell session creation
    console.log('[5/9] Testing PowerShell session creation...');
    const psResp = await sendControl({
      op: 'create',
      shell: 'powershell',
      name: 'e2e-powershell',
      cwd: ROOT_DIR,
    });
    assert.strictEqual(psResp.ok, true, `Create powershell failed: ${psResp.error}`);
    const psId = psResp.session.id;
    createdIds.push(psId);

    const psClient = await attachClient(psId);
    await sleep(700);
    psClient.sendInput('Write-Output "PS_OK_$PID"\r');
    await psClient.waitFor(/PS_OK_\d+/, 10000);
    const psPeek = await sendControl({ op: 'peek', id: psId, lines: 15 });
    assert.ok(/PS_OK_\d+/.test(psPeek.lines.join('\n')), `PowerShell peek missing PS_OK_<pid>`);
    psClient.destroyAbruptly();
    passed++;
    console.log('      PASS (PowerShell session verified)');

    // Test 6: WSL graceful check when no distro installed
    console.log('[6/9] Testing WSL graceful error handling...');
    const wslResp = await sendControl({ op: 'create', shell: 'wsl', name: 'e2e-wsl', cwd: ROOT_DIR });
    assert.strictEqual(wslResp.ok, false, 'Expected WSL create to fail gracefully with no distro installed');
    assert.ok(
      String(wslResp.error || '').includes('No WSL Linux distribution is installed'),
      `Unexpected WSL error message: ${wslResp.error}`
    );
    passed++;
    console.log('      PASS (WSL returned clean actionable message)');

    // Test 7: Clean process tree termination (kill)
    console.log('[7/9] Testing kill terminates shell AND descendant python.exe process...');
    const treeResp = await sendControl({
      op: 'create',
      shell: 'git-bash',
      name: 'e2e-kill-tree',
      cwd: ROOT_DIR,
    });
    assert.strictEqual(treeResp.ok, true, `Create kill-tree session failed: ${treeResp.error}`);
    const treeId = treeResp.session.id;
    const shellPid = treeResp.session.pid;
    createdIds.push(treeId);

    const treeClient = await attachClient(treeId);
    await sleep(600);
    treeClient.sendInput(`"${nodeMsys}" -e "console.log('CHILD_PID='+process.pid); setTimeout(()=>{}, 300000);"\r`);
    await treeClient.waitFor(/CHILD_PID=\d+/, 10000);
    const m = stripAnsi(treeClient.getOutput()).match(/CHILD_PID=(\d+)/);
    assert.ok(m, 'Failed to parse CHILD_PID');
    const childPid = Number(m[1]);
    assert.strictEqual(isPidAlive(childPid), true, `Child python PID ${childPid} should be alive before kill`);

    const killRes = await sendControl({ op: 'kill', id: treeId });
    assert.strictEqual(killRes.ok, true, `Kill failed: ${killRes.error}`);
    createdIds.splice(createdIds.indexOf(treeId), 1);

    await sleep(800);
    assert.strictEqual(isPidAlive(shellPid), false, `Shell PID ${shellPid} still alive after kill`);
    assert.strictEqual(isPidAlive(childPid), false, `Child python PID ${childPid} still alive after kill`);
    passed++;
    console.log(`      PASS (shell PID ${shellPid} and child PID ${childPid} both terminated cleanly)`);

    // Test 8: Registry PATH reconstruction & user CLI resolution in Git Bash
    console.log('[8/9] Testing HKLM+HKCU Registry PATH reconstruction & pterm/CLI resolution in Git Bash...');
    const envResp = await sendControl({
      op: 'create',
      shell: 'git-bash',
      name: 'e2e-env-path',
      cwd: ROOT_DIR,
    });
    assert.strictEqual(envResp.ok, true, `Create env-path session failed: ${envResp.error}`);
    const envId = envResp.session.id;
    createdIds.push(envId);

    const hasAgy = fs.existsSync(path.join(process.env.LOCALAPPDATA || '', 'agy', 'bin', 'agy.exe'));
    const envClient = await attachClient(envId);
    await sleep(600);
    const checkCmd = hasAgy
      ? 'which pterm node agy && echo "ENV_PATH_OK"\r'
      : 'which pterm node && echo "ENV_PATH_OK"\r';
    envClient.sendInput(checkCmd);
    await envClient.waitFor('ENV_PATH_OK', 10000);
    const envOut = stripAnsi(envClient.getOutput());
    assert.ok(envOut.includes('ENV_PATH_OK'), `Registry PATH check failed. Got:\n${envOut}`);
    envClient.destroyAbruptly();
    passed++;
    console.log(`      PASS (Git Bash resolved pterm, node${hasAgy ? ', agy' : ''} cleanly)`);

    console.log('[9/9] Testing viewer rename, shell title changes and reattachment...');
    const viewer = spawn(PTERM_EXE, ['attach', envId], { windowsHide: true });
    let output = '';
    viewer.stdout.setEncoding('utf8').on('data', chunk => { output += chunk; });
    const waitForOutput = async (text) => {
      const deadline = Date.now() + 10000;
      while (!output.includes(text) && Date.now() < deadline) await sleep(50);
      assert.ok(output.includes(text), `Expected ${text} in viewer output: ${output.slice(-600)}`);
    };
    try {
      await waitForOutput(envResp.session.windowTitle);
      const renamed = await sendControl({ op: 'rename', id: envId, name: 'Build worker' });
      const title = `[PTerm] Build worker (${envId})`;
      assert.strictEqual(renamed.session.windowTitle, title);
      await waitForOutput(title);
      viewer.stdin.write("cd / && printf '\\033]2;prompt-title\\007%s%s\\n' TITLE_ OK\r");
      await waitForOutput('TITLE_OK');
      assert.doesNotMatch(output, /\x1b\][02];prompt-title/, 'Shell overwrote the session title');
      const reattached = await attachClient(envId);
      try { await reattached.waitFor('\x1b]0;' + title + '\x07'); }
      finally { reattached.destroyAbruptly(); }
    } finally {
      viewer.kill();
    }
    passed++;
    console.log('      PASS (renamed viewer retained its title)');

    console.log(`\nPASS: ${passed}/9`);
  } finally {
    for (const id of createdIds) {
      try { await sendControl({ op: 'kill', id }); } catch (_) {}
    }
  }
}

run().catch((err) => {
  console.error('\nFAIL:', err);
  process.exit(1);
});
