'use strict';
// Independent Codex homes; credentials are managed exclusively by Codex/keyring.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const childProcess = require('node:child_process');
const { StringDecoder } = require('node:string_decoder');
const SLOTS = ['a','b','c','d','e'];

const ERRORS = {
  invalid_argument:'参数无效', missing_environment:'缺少运行环境', unsafe_path:'账号目录不安全',
  busy:'账号操作正在进行或上次操作未正常结束', not_connected:'账号尚未连接',
  already_connected:'账号已连接', no_candidate:'没有待确认账号', duplicate_account:'该账号已连接到另一个位置',
  identity_mismatch:'账号身份已改变', identity_unavailable:'无法确认账号身份',
  auth_failed:'账号授权失败', invalid_url:'授权地址不安全', timeout:'操作超时',
  cancelled:'操作已取消', server_error:'账号服务暂不可用', invalid_response:'账号服务返回异常',
  storage_error:'账号资料无法读写', codex_launch_failed:'Codex 查询程序无法启动',
  codex_transport_closed:'与本机 Codex 查询程序的连接已关闭', rate_limited:'额度查询受到限流'
};
class SafeError extends Error {
  constructor(code, rpcCode, rpcMethod) { super(code); this.code = code; this.rpcCode = rpcCode; this.rpcMethod = rpcMethod; }
}
function fail(code) { throw new SafeError(code); }
function safeId(s) { return typeof s === 'string' && /^[a-zA-Z0-9_-]{1,200}$/.test(s); }
function emailMask(email) {
  if (typeof email !== 'string') return '';
  const match = /^([a-zA-Z0-9][a-zA-Z0-9.!#$%&'*+\/=\?^_`{|}~-]*)@([a-zA-Z0-9](?:[a-zA-Z0-9.-]{0,251}[a-zA-Z0-9])?)$/.exec(email);
  if (!match) return '';
  const local = match[1];
  const prefix = local.length > 2 && /^[a-zA-Z0-9]{2}/.test(local) ? local.slice(0,2) : local[0];
  return prefix + '***@' + match[2].toLowerCase();
}
// Match PlanNames.Normalize aliases without rewriting the stored spelling.
function specificPro(s) {
  return /^pro(?:lite|max|100|200|500|_[0-9]+)$/i.test(s.replace(/ /g,''));
}
function plan(s) {
  if (typeof s !== 'string' || s.length > 64) return '';
  return /^[a-z0-9_]+$/.test(s) || /^pro$/i.test(s) || specificPro(s) ? s : '';
}
function validIdentity(x) {
  return x && safeId(x.userId) && safeId(x.accountId) && typeof x.emailMask === 'string' &&
    (x.emailMask === '' || /^[a-zA-Z0-9]{1,2}\*\*\*@[a-zA-Z0-9.-]{1,253}$/.test(x.emailMask)) &&
    typeof x.plan === 'string' && plan(x.plan) === x.plan;
}
function same(a,b) { return a.userId === b.userId && a.accountId === b.accountId; }
function publicIdentity(x) { return {userId:x.userId,accountId:x.accountId,emailMask:x.emailMask,plan:x.plan}; }
function assertPath(p) {
  const absolute = path.resolve(p);
  let current = path.parse(absolute).root;
  for (const segment of absolute.slice(current.length).split(path.sep).filter(Boolean)) {
    current = path.join(current, segment);
    try { const st = fs.lstatSync(current); if (st.isSymbolicLink()) fail('unsafe_path'); }
    catch (e) { if (e instanceof SafeError) throw e; if (e.code !== 'ENOENT') fail('unsafe_path'); }
  }
  return absolute;
}
// Node's lstat identifies symlinks/junctions, but not every Windows reparse tag.
// Ask Windows for attributes as well; an unavailable check fails closed.
function rejectWindowsReparse(paths, checked) {
  if (process.platform !== 'win32') return;
  const all = new Set();
  for (const p of paths) {
    let current = path.resolve(p);
    for (;;) {
      if (!checked || !checked.has(current)) all.add(current);
      const parent = path.dirname(current);
      if (parent === current) break;
      current = parent;
    }
  }
  if (all.size === 0) return;
  const input = JSON.stringify(Array.from(all));
  const helper = process.env.QUOTA_PATH_CHECKER;
  if (helper) {
    const result = childProcess.spawnSync(helper, ['--check-account-paths'],
      {input, encoding:'utf8', windowsHide:true, timeout:10000, maxBuffer:4096});
    if (result.error || result.status !== 0) fail('unsafe_path');
    if (checked) for (const item of all) checked.add(item);
    return;
  }
  const systemRoot = process.env.SystemRoot || process.env.SYSTEMROOT;
  if (!systemRoot) fail('unsafe_path');
  const powershell = path.join(systemRoot,'System32','WindowsPowerShell','v1.0','powershell.exe');
  const script = '$ErrorActionPreference="Stop"; [Console]::InputEncoding=[Text.Encoding]::UTF8; try { $paths=ConvertFrom-Json ([Console]::In.ReadToEnd()); foreach($p in $paths) { if(Test-Path -LiteralPath $p) { $a=(Get-Item -Force -LiteralPath $p).Attributes; if(($a -band [IO.FileAttributes]::ReparsePoint) -ne 0) {exit 3} } }; exit 0 } catch { exit 4 }';
  const result = childProcess.spawnSync(powershell,['-NoLogo','-NoProfile','-NonInteractive','-Command',script],{input,encoding:'utf8',windowsHide:true,timeout:10000,maxBuffer:4096});
  if (result.error || result.status !== 0) fail('unsafe_path');
  if (checked) for (const item of all) checked.add(item);
}
function ensureDirectory(p) { assertPath(p); fs.mkdirSync(p, {recursive:true}); assertPath(p); if (!fs.statSync(p).isDirectory()) fail('unsafe_path'); }
function ensureConfig(home) {
  const file = path.join(home,'config.toml');
  const expected = 'cli_auth_credentials_store = "keyring"\nmodel_provider = "openai"\n';
  assertPath(file);
  try { fs.writeFileSync(file,expected,{flag:'wx',mode:0o600}); }
  catch(e) {
    if (e.code !== 'EEXIST') throw e;
    assertPath(file);
    if (!fs.lstatSync(file).isFile() || fs.statSync(file).size > 1024 || fs.readFileSync(file,'utf8') !== expected) fail('unsafe_path');
  }
}
function assertNoPlaintext(home) {
  const file = path.join(home,'auth.json');
  try { fs.lstatSync(file); fail('auth_failed'); }
  catch(e) { if (e instanceof SafeError) throw e; if (e.code !== 'ENOENT') fail('unsafe_path'); }
}
function readSnapshot(root) {
  const file = path.join(root,'accounts.json'); assertPath(file);
  let data;
  try { data = fs.readFileSync(file); } catch(e) { if (e.code === 'ENOENT') return null; fail('storage_error'); }
  if (data.length > 32768) fail('storage_error');
  const raw = data.toString('utf8');
  if (!Buffer.from(raw).equals(data)) fail('storage_error');
  return raw;
}
function parseState(raw) {
  if (raw === null) return {version:1,accounts:{}};
  if (Buffer.byteLength(raw) > 32768) fail('storage_error');
  let state; try { state = JSON.parse(raw); } catch (_) { fail('storage_error'); }
  if (!state || state.version !== 1 || !state.accounts || typeof state.accounts !== 'object' ||
      Array.isArray(state.accounts) || Object.keys(state.accounts).some(key => !SLOTS.includes(key))) fail('storage_error');
  const out = {version:1,accounts:{}};
  for (const slot of SLOTS) {
    const x = state.accounts[slot]; if (x === undefined) continue;
    if (!x || typeof x.connected !== 'boolean' || !validIdentity(x.identity)) fail('storage_error');
    out.accounts[slot] = {connected:x.connected,identity:publicIdentity(x.identity)};
    readSource(x,out.accounts[slot],slot);
    if (x.candidate !== undefined) {
      if (!x.connected || !x.candidate || !validIdentity(x.candidate.identity)) fail('storage_error');
      out.accounts[slot].candidate = {identity:publicIdentity(x.candidate.identity)};
      readSource(x.candidate,out.accounts[slot].candidate,slot);
    }
    if (x.confirmedAt !== undefined) {
      if (!x.connected || !Number.isSafeInteger(x.confirmedAt) || x.confirmedAt < 0) fail('storage_error');
      out.accounts[slot].confirmedAt = x.confirmedAt;
    }
  }
  return out;
}
// Persist only source location and masked identity; never read or copy credential files.
function readSource(x,out,slot) {
  if (x.source === 'current') {
    if (x.home !== undefined || typeof x.currentHome !== 'string' || !path.isAbsolute(x.currentHome) ||
        x.currentHome.includes('\0') || x.currentHome.length > 4096) fail('storage_error');
    out.source = 'current'; out.currentHome = x.currentHome;
  } else {
    if (x.currentHome !== undefined || (x.source !== undefined && x.source !== 'independent')) fail('storage_error');
    if (x.home !== undefined) {
      if (typeof x.home !== 'string' || !new RegExp('^home-' + slot + '-[a-f0-9]{32}$').test(x.home)) fail('storage_error');
      out.home = x.home;
    }
  }
}
function sourceOf(x) { return x && x.source === 'current' ? 'current' : 'independent'; }
function candidateOf(x) { return x && (x.candidate || (!x.connected ? x : null)); }
function duplicate(state,slot,found) {
  return SLOTS.some(s => s !== slot && state.accounts[s] &&
    [state.accounts[s],candidateOf(state.accounts[s])].some(x => x && x.identity.userId === found.userId));
}
function currentLocation(options) {
  const home = options.currentHome || process.env.CODEX_HOME || (process.env.USERPROFILE && path.join(process.env.USERPROFILE,'.codex'));
  if (!home || typeof home !== 'string' || !path.isAbsolute(home)) fail('missing_environment');
  const resolved = assertPath(home); rejectWindowsReparse([resolved]);
  if (!fs.existsSync(resolved) || !fs.statSync(resolved).isDirectory()) fail('auth_failed');
  return fs.realpathSync(resolved);
}
function saveState(root,state,lock) {
  const file = path.join(root,'accounts.json'); assertPath(file);
  const raw = JSON.stringify(state);
  parseState(raw); // Never commit a snapshot the next launch would reject.
  const tmp = path.join(root,'.accounts-' + crypto.randomBytes(16).toString('hex') + '.tmp');
  const fd = fs.openSync(tmp,'wx',0o600);
  try {
    try { fs.writeFileSync(fd,raw); fs.fsyncSync(fd); } finally { fs.closeSync(fd); }
    if (readLockOwner(lock.dir)?.nonce !== lock.nonce) fail('busy');
    if (readSnapshot(root) !== lock.snapshot) fail('storage_error');
    fs.renameSync(tmp,file);
  } catch(e) { try { fs.unlinkSync(tmp); } catch (_) {} throw e; }
}
function validPid(pid) { return Number.isSafeInteger(pid) && pid > 0 && pid <= 2147483647; }
function processStatus(pid) {
  if (!validPid(pid)) return 'unknown';
  try { process.kill(pid,0); return 'alive'; } catch(e) { return e.code === 'ESRCH' ? 'dead' : 'unknown'; }
}
const LOCAL_COMMANDS = ['list','cancel','unbind'];
const RPC_COMMANDS = ['login','query','confirm','discover','bind-current'];
function readLockOwner(dir) {
  const file = path.join(dir,'owner.json'); assertPath(dir); assertPath(file);
  try {
    const st = fs.lstatSync(file);
    if (!st.isFile() || st.size > 4096) return null;
    const owner = JSON.parse(fs.readFileSync(file,'utf8'));
    if (!owner || !validPid(owner.pid) || typeof owner.nonce !== 'string' || !/^[a-f0-9]{48}$/.test(owner.nonce) ||
        (owner.childPid !== null && !validPid(owner.childPid))) return null;
    const {command,slot,format,phase,childPid} = owner;
    if (Object.keys(owner).some(key => !['command','slot','nonce','pid','childPid','format','phase'].includes(key))) return null;
    if (path.basename(dir) === '.lock-recovery') {
      if (command !== 'recover' || format !== 2) return null;
    } else if (!LOCAL_COMMANDS.includes(command) && !RPC_COMMANDS.includes(command)) return null;
    if (['list','discover','recover'].includes(command) ? slot !== undefined : !SLOTS.includes(slot)) return null;
    if (format === undefined && phase === undefined) return LOCAL_COMMANDS.includes(command) && childPid !== null ? null : owner;
    if (format !== 2 || !['prepared','starting','running'].includes(phase) ||
        (phase === 'running') !== (childPid !== null) ||
        (phase !== 'prepared' && !RPC_COMMANDS.includes(command))) return null;
    return owner;
  } catch (_) { return null; }
}
// Only needed after a crash between marking spawn and publishing the child PID.
// On Windows direct children retain their creator PID after the creator exits.
// A failed or unavailable inventory is not evidence that the child is gone.
function noRemainingChild(pid) {
  const systemRoot = process.env.SystemRoot || process.env.SYSTEMROOT;
  if (process.platform !== 'win32' || !systemRoot || !validPid(pid)) return false;
  const powershell = path.join(systemRoot,'System32','WindowsPowerShell','v1.0','powershell.exe');
  const script = '$ErrorActionPreference="Stop"; if(Get-CimInstance Win32_Process -Filter "ParentProcessId=' +
    pid + '" -Property ProcessId) {exit 1}; [Console]::Write("clear")';
  const result = childProcess.spawnSync(powershell,['-NoLogo','-NoProfile','-NonInteractive','-Command',script],
    {encoding:'utf8',windowsHide:true,timeout:10000,maxBuffer:4096});
  return !result.error && result.status === 0 && result.stdout === 'clear';
}
function abandoned(owner) {
  if (!owner || processStatus(owner.pid) !== 'dead') return false;
  if (owner.childPid !== null) return processStatus(owner.childPid) === 'dead';
  if (owner.format === 2) return owner.phase === 'prepared' ||
    (owner.phase === 'starting' && noRemainingChild(owner.pid));
  // Legacy RPC owners with null childPid may already have spawned Codex.
  return LOCAL_COMMANDS.includes(owner.command);
}
// Legacy clients could crash between mkdir and publishing owner.json, or
// between unlink and rmdir. A quiet interval merely filters new operations.
// Reclaim only after checking the processes and re-reading the same objects.
function lockSnapshot(dir) {
  const names = fs.readdirSync(dir).sort();
  if (names.length > 3 || names.some(n => !/^(?:owner\.json|cancel|owner-[a-f0-9]{48}\.tmp)$/.test(n))) return null;
  const files = [dir,...names.map(n => path.join(dir,n))];
  const stamp = [];
  for (const file of files) {
    const s = fs.lstatSync(assertPath(file),{bigint:true});
    if (!(file === dir ? s.isDirectory() : s.isFile() && s.size <= 4096n && s.nlink === 1n) ||
        !s.ino || !(s.birthtimeMs > 0n && s.mtimeMs > 0n) ||
        s.birthtimeMs > Date.now()-3000 || s.mtimeMs > Date.now()-3000) return null;
    stamp.push([path.basename(file),s.dev,s.ino,s.birthtimeNs,s.mtimeNs,s.ctimeNs,s.size].join(':'));
  }
  return {files,stamp:stamp.join('|')};
}

// Account workers run as node accounts.js. Their Codex child may outlive
// them. Inspect only matching runtime names locally; emit no command lines.
// Reading files with FileShare.None also protects a writer publishing a PID.
const CHECK_IDLE = String.raw`
$ErrorActionPreference='Stop'
[Console]::InputEncoding=[Text.Encoding]::UTF8
$data=ConvertFrom-Json ([Console]::In.ReadToEnd())
if ([IO.DriveInfo]::new($data.drive).DriveType -ne 'Fixed') {exit 1}
$filter=($data.names | ForEach-Object { "Name='$_'" }) -join ' OR '
function AssertIdle {
  $seen=$false
  foreach ($p in (Get-CimInstance Win32_Process -Filter $filter -Property Name,ProcessId,CommandLine)) {
    if ($p.ProcessId -eq $data.self) { $seen=$true; continue }
    if (!$p.CommandLine -or $p.CommandLine -match '(?:^|[\\/"\s])accounts\.js"?\s+"?(?:query|login|confirm|bind-current|discover|cancel|unbind)(?:["\s]|$)' -or
        ($p.CommandLine -match '\bapp-server\b' -and $p.CommandLine -match '--stdio' -and
         $p.CommandLine -match 'model_provider|cli_auth_credentials_store')) {exit 1}
  }
  if (!$seen) {exit 1}
}
AssertIdle
foreach ($file in $data.files) {
  $stream=[IO.File]::Open($file,'Open','Read','None')
  $stream.Dispose()
}
Start-Sleep -Milliseconds 150
AssertIdle
[Console]::Write('idle')
`;
function idleWorkers(files) {
  const names = [...new Set(['node.exe','codex.exe',path.basename(process.execPath),
    path.basename(process.env.CODEX_CLI_PATH || 'codex.exe')])];
  if (names.some(n => !/^[a-z0-9_.-]+\.exe$/i.test(n))) return false;
  const system = process.env.SystemRoot;
  if (!system) return false;
  const powershell = path.join(system,'System32','WindowsPowerShell','v1.0','powershell.exe');
  const input = JSON.stringify({self:process.pid,drive:files[0].slice(0,3),names,files:files.slice(1)});
  const result = childProcess.spawnSync(powershell,['-NoLogo','-NoProfile','-NonInteractive','-Command',CHECK_IDLE],
    {input,encoding:'utf8',windowsHide:true,timeout:8000,maxBuffer:4096});
  return !result.error && result.status === 0 && result.stdout === 'idle';
}
function isolateUnowned(dir) {
  if (process.platform !== 'win32' || !/^[a-z]:[\\]/i.test(dir)) return false;
  try {
    const first = lockSnapshot(dir);
    if (!first) return false;
    rejectWindowsReparse(first.files);
    for (const file of first.files.slice(1)) {
      // A truncated/legacy owner may still have trustworthy live PID hints.
      const raw = fs.readFileSync(file,'utf8');
      for (const match of raw.matchAll(/"(?:pid|childPid)"\s*:\s*"?(\d+)/gi)) {
        if (processStatus(Number(match[1])) !== 'dead') return false;
      }
    }
    if (!idleWorkers(first.files)) return false;
    const id = crypto.createHash('sha256').update(first.stamp).digest('hex').slice(0,48);
    const target = assertPath(path.join(path.dirname(dir),'.lock-stale-' + id));
    if (fs.existsSync(target)) return false;
    const second = lockSnapshot(dir);
    if (!second || first.stamp !== second.stamp) return false;
    fs.renameSync(dir,target);
    return true;
  } catch (_) { return false; }
}
function isolateAbandoned(dir) {
  const first = readLockOwner(dir);
  if (!abandoned(first)) {
    const legacy = first && first.format === undefined && first.childPid === null && RPC_COMMANDS.includes(first.command) &&
      processStatus(first.pid) === 'dead' && noRemainingChild(first.pid);
    if ((!first || legacy) && isolateUnowned(dir)) return;
    fail('busy');
  }
  const second = readLockOwner(dir);
  if (JSON.stringify(first) !== JSON.stringify(second) || !abandoned(second)) fail('busy');
  // The nonempty destination is permanent and unique per owner. A delayed
  // contender cannot rename a successor over a previously isolated lock.
  const isolated = path.join(path.dirname(dir),'.lock-stale-' + first.nonce);
  assertPath(isolated);
  try { fs.renameSync(dir,isolated); } catch (_) { fail('busy'); }
}
function removePrivateLock(dir) {
  assertPath(dir);
  for (const name of ['cancel','owner.json']) {
    try { fs.unlinkSync(path.join(dir,name)); } catch (_) {}
  }
  try { fs.rmdirSync(dir); } catch (_) {}
}
function publishLock(dir,command,slot) {
  assertPath(dir);
  try { fs.lstatSync(dir); return null; } catch(e) { if (e.code !== 'ENOENT') throw e; }
  const nonce = crypto.randomBytes(24).toString('hex');
  const owner = {command,slot,nonce,pid:process.pid,childPid:null,format:2,phase:'prepared'};
  // Publish a populated directory in one step. Crashes during creation or
  // cleanup can leave private debris, never an empty public lock.
  const staging = dir + '-new-' + nonce;
  fs.mkdirSync(staging);
  let published = false;
  try {
    fs.writeFileSync(path.join(staging,'owner.json'),JSON.stringify(owner),{flag:'wx',mode:0o600});
    try { fs.renameSync(staging,dir); }
    catch(e) {
      if (fs.existsSync(dir) || ['EEXIST','ENOTEMPTY','EPERM','EACCES'].includes(e.code)) return null;
      throw e;
    }
    published = true;
    return {dir,nonce,owner};
  } finally { if (!published) removePrivateLock(staging); }
}
function acquire(root,command,slot) {
  const dir = path.join(root,'.lock');
  const lock = publishLock(dir,command,slot);
  if (lock) return lock;
  // A legacy recovery guard must pass the same checks as the primary lock.
  const guardDir = path.join(root,'.lock-recovery');
  let guard = publishLock(guardDir,'recover');
  if (!guard) {
    isolateAbandoned(guardDir);
    guard = publishLock(guardDir,'recover');
    if (!guard) fail('busy');
  }
  try {
    isolateAbandoned(dir);
    return publishLock(dir,command,slot) || fail('busy');
  } finally { release(guard); }
}
function updateOwner(lock,phase,childPid) {
  const file = path.join(lock.dir,'owner.json'), temp = path.join(lock.dir,'owner-' + lock.nonce + '.tmp');
  assertPath(file); assertPath(temp);
  if (readLockOwner(lock.dir)?.nonce !== lock.nonce) fail('busy');
  const owner = {...lock.owner,phase,childPid};
  fs.writeFileSync(temp,JSON.stringify(owner),{flag:'wx',mode:0o600});
  try { fs.renameSync(temp,file); } catch(e) { try { fs.unlinkSync(temp); } catch (_) {} throw e; }
  lock.owner = owner;
}
function release(lock) {
  if (readLockOwner(lock.dir)?.nonce !== lock.nonce) return;
  const retired = lock.dir + '-done-' + lock.nonce;
  try { fs.renameSync(lock.dir,retired); } catch (_) { return; }
  removePrivateLock(retired);
}
function cancelled(lock) {
  const file = path.join(lock.dir,'cancel'); assertPath(file);
  try { return fs.readFileSync(file,'utf8') === lock.nonce; } catch(e) { if (e.code === 'ENOENT') return false; fail('unsafe_path'); }
}
function isolatedEnv(home) {
  const env = {};
  const allowed = new Set(['SYSTEMROOT','WINDIR','PATH','PATHEXT','USERPROFILE','HOMEDRIVE','HOMEPATH','LOCALAPPDATA','APPDATA','TEMP','TMP','COMSPEC','NUMBER_OF_PROCESSORS','PROCESSOR_ARCHITECTURE','HTTP_PROXY','HTTPS_PROXY','ALL_PROXY','NO_PROXY','http_proxy','https_proxy','all_proxy','no_proxy']);
  for (const key of Object.keys(process.env)) if (allowed.has(key.toUpperCase())) env[key] = process.env[key];
  env.CODEX_HOME = home;
  return env;
}
class Rpc {
  constructor(exe,home,spawn,abort,currentSource) {
    this.pending = new Map(); this.notices = []; this.next = 1; this.buffer = ''; this.outputBytes = 0; this.processExited = false;
    this.decoder = new StringDecoder('utf8');
    const args = currentSource ? ['-c','model_provider="openai"','app-server','--stdio'] : ['-c','cli_auth_credentials_store="keyring"','-c','model_provider="openai"','app-server','--stdio'];
    this.proc = spawn(exe,args,{cwd:home,env:isolatedEnv(home),stdio:['pipe','pipe','pipe'],windowsHide:true});
    this.exit = new Promise(resolve => {
      const exited = () => { this.processExited = true; resolve(); };
      this.proc.once('exit',exited);
      // A final RPC response can still arrive after the process has exited.
      this.proc.once('close',() => { exited(); this.stop('codex_transport_closed'); });
      this.proc.on('error',() => {
        if (!this.proc.pid) {
          exited();
          this.stop('codex_launch_failed');
        } else if (!this.processExited) this.stop('codex_transport_closed');
      });
    });
    this.proc.stdout.on('data',d => this.data(d));
    this.proc.stdout.on('error',() => this.stop('codex_transport_closed'));
    this.proc.stderr.on('data',() => {});
    this.proc.stderr.on('error',() => {});
    this.proc.stdin.on('error',() => { if (!this.processExited) this.stop('codex_transport_closed'); });
    this.onAbort = () => this.stop(abort.reason instanceof SafeError ? abort.reason.code : 'cancelled');
    abort.addEventListener('abort',this.onAbort,{once:true});
    if (abort.aborted) this.onAbort();
  }
  stop(code) { this.failure = this.failure || code; for (const p of this.pending.values()) p.reject(new SafeError(this.failure,undefined,p.method)); this.pending.clear(); if (this.noticeWait) { const n = this.noticeWait; this.noticeWait = null; n.reject(new SafeError(this.failure)); } }
  data(chunk) {
    if (this.failure) return;
    this.outputBytes += Buffer.byteLength(chunk);
    if (this.outputBytes > 4194304) return this.stop('invalid_response');
    // Byte boundaries need not be character or line boundaries. Only the
    // unfinished line carries over; a single read may contain many valid lines.
    const text = this.decoder.write(chunk);
    let start = 0, end;
    while ((end = text.indexOf('\n',start)) >= 0) {
      if (this.buffer.length + end - start > 1048576) return this.stop('invalid_response');
      const line = this.buffer + text.slice(start,end);
      this.buffer = '';
      start = end + 1;
      if (!line.trim()) continue;
      let m; try { m = JSON.parse(line); } catch (_) { return this.stop('invalid_response'); }
      if (m && this.pending.has(m.id)) {
        const p = this.pending.get(m.id); this.pending.delete(m.id);
        if (m.error || !m.result || typeof m.result !== 'object') {
          const code = m.error && Number.isSafeInteger(m.error.code) ? m.error.code : undefined;
          p.reject(new SafeError(code === 429 ? 'rate_limited' : 'server_error',code,p.method));
        } else p.resolve(m.result);
      }
      else if (m && m.method === 'account/login/completed') { if (this.noticeWait) { const n = this.noticeWait; this.noticeWait = null; n.resolve(m.params); } else if (this.notices.length < 4) this.notices.push(m.params); else return this.stop('invalid_response'); }
    }
    this.buffer += text.slice(start);
    if (this.buffer.length > 1048576) this.stop('invalid_response');
  }
  call(method,params) {
    if (this.failure) return Promise.reject(new SafeError(this.failure,undefined,method));
    const id = this.next++;
    return new Promise((resolve,reject) => { this.pending.set(id,{resolve,reject,method}); try { this.proc.stdin.write(JSON.stringify({jsonrpc:'2.0',id,method,params})+'\n'); } catch (_) { this.stop('codex_transport_closed'); } });
  }
  async init() {
    await this.call('initialize',{clientInfo:{name:'quota-tray',version:'1.0.0'},capabilities:{experimentalApi:true}});
    try { this.proc.stdin.write(JSON.stringify({jsonrpc:'2.0',method:'initialized',params:{}})+'\n'); }
    catch (_) { this.stop('codex_transport_closed'); throw new SafeError(this.failure); }
  }
  notification() { if (this.failure) return Promise.reject(new SafeError(this.failure)); if (this.notices.length) return Promise.resolve(this.notices.shift()); return new Promise((resolve,reject) => { this.noticeWait = {resolve,reject}; }); }
  async close() {
    if (!this.processExited) { try { this.proc.kill(); } catch (_) {} }
    if (this.processExited) return true;
    let timer;
    const result = await Promise.race([this.exit.then(() => true),new Promise(resolve => { timer = setTimeout(() => resolve(false),3000); })]);
    clearTimeout(timer);
    return result;
  }
}
async function activeSession(rpc) {
  const sessions = await rpc.call('accountSession/list',{refreshWorkspaceMetadata:false});
  if (!Array.isArray(sessions.sessions) || !safeId(sessions.activeSessionId)) fail('identity_unavailable');
  const active = sessions.sessions.filter(s => s && s.isActive === true);
  if (active.length !== 1 || active[0].sessionId !== sessions.activeSessionId || !safeId(active[0].userId)) fail('identity_unavailable');
  return active[0];
}
async function identity(rpc) {
  const account = await rpc.call('account/read',{refreshToken:false});
  if (!account.account || account.account.type !== 'chatgpt') fail('auth_failed');
  const active = await activeSession(rpc);
  if (safeId(account.userId) && account.userId !== active.userId) fail('identity_mismatch');
  const selected = active.selectedWorkspaceAccountId;
  const routing = account.workspaceRouting && account.workspaceRouting.chatgptAccountId;
  if (selected && routing && selected !== routing) fail('identity_mismatch');
  const accountId = selected || routing;
  if (!safeId(accountId)) fail('identity_unavailable');
  return {userId:active.userId,accountId,emailMask:emailMask(account.account.email),plan:plan(account.account.planType)};
}
async function queryIdentity(rpc, binding) {
  // Without a stable workspace the full read is still required. Routine polls
  // can verify the active managed session without another workspace routing read.
  const active = await activeSession(rpc);
  const accountId = active.selectedWorkspaceAccountId;
  if (accountId == null || accountId === '') return identity(rpc);
  if (!safeId(accountId)) fail('identity_unavailable');
  // Session lookup verifies identity only. Leave plan absent until both reads finish.
  return {userId:active.userId,accountId,emailMask:emailMask(active.email) || binding.emailMask};
}
function codexRateLimits(reply) {
  // In a multi-limit reply the compatibility snapshot can belong to a model.
  // A missing or broken Codex entry must not fall back to that snapshot.
  const byId = reply.rateLimitsByLimitId;
  let item = reply.rateLimits;
  if (byId != null) {
    if (typeof byId !== 'object' || Array.isArray(byId) || !Object.hasOwn(byId,'codex')) fail('invalid_response');
    item = byId.codex;
  }
  // Legacy single snapshots may lack an ID. Never ignore a contradictory ID.
  if (!item || typeof item !== 'object' || Array.isArray(item) ||
      (item.limitId != null && item.limitId !== 'codex') ||
      (item.limit_id != null && item.limit_id !== 'codex')) fail('invalid_response');
  return item;
}
function win(w) {
  if (w == null) return null;
  if (!w || !Number.isFinite(w.usedPercent) || w.usedPercent < 0 || w.usedPercent > 100 ||
      (!Number.isSafeInteger(w.windowDurationMins) || w.windowDurationMins <= 0) ||
      (w.resetsAt != null && (!Number.isSafeInteger(w.resetsAt) || w.resetsAt < 0 || w.resetsAt > 253402300799))) return null;
  return {used:w.usedPercent,windowMins:w.windowDurationMins,resetsAt:safeUnix(w.resetsAt)};
}
function safeUnix(v) {
  return Number.isSafeInteger(v) && v >= 0 && v <= 253402300799 ? v : 0;
}
function creditId(id) {
  // Keep ordinary IDs unchanged. Reserve the digest namespace so an opaque
  // server ID cannot alias a compacted one. Cap escaped IDs too: 50 entries
  // must fit the bridge's 32768-character JSON line, even with control codes.
  if (id.length <= 128 && !/^sha256:[a-f0-9]{64}$/.test(id) && JSON.stringify(id).length <= 2 * 128 + 2) return id;
  return 'sha256:' + crypto.createHash('sha256').update(id,'utf16le').digest('hex');
}
function parseResetCredits(raw, sampledAt) {
  if (!raw || typeof raw !== 'object' || !Number.isSafeInteger(raw.availableCount) || raw.availableCount < 0) return null;
  const availableCount = raw.availableCount;
  if (!Array.isArray(raw.credits))
    return {availableCount,hasDetails:false,detailsIncomplete:raw.credits != null,credits:[]};
  const cap = 50, active = new Map(), history = new Map();
  const now = Math.floor(sampledAt / 1000);
  let detailsIncomplete = false;
  for (const c of raw.credits) {
    if (!c || typeof c.id !== 'string' || !c.id) {
      detailsIncomplete = true;
      continue;
    }
    const id = creditId(c.id);
    if (active.has(id)) continue;
    const expiresAt = safeUnix(c.expiresAt);
    const status = typeof c.status === 'string' && c.status.length <= 32 ? c.status : 'unknown';
    // Match ResetCreditTracker.IsActiveItem. Keep historical evidence for
    // the ledger, but never let it displace a distinct, available credit.
    const live = (!status || status === 'available') && (!expiresAt || expiresAt > now);
    const target = live ? active : history;
    if (live) history.delete(id);
    if (target.has(id)) continue;
    if (target.size >= cap) { detailsIncomplete = true; continue; }
    target.set(id,{id,grantedAt:safeUnix(c.grantedAt),
      usedAt:safeUnix(c.usedAt) || safeUnix(c.redeemedAt) || safeUnix(c.consumedAt),expiresAt,status});
  }
  if (active.size !== availableCount || active.size + history.size > cap) detailsIncomplete = true;
  const credits = [...active.values(),...history.values()].slice(0,cap);
  const hasDetails = credits.length > 0 || availableCount === 0;
  return {availableCount,hasDetails,detailsIncomplete,credits};
}
function validateUrl(s) {
  if (typeof s !== 'string' || s.length > 8192) fail('invalid_url');
  let u; try { u = new URL(s); } catch (_) { fail('invalid_url'); }
  const authority = /^https:\/\/([^/?#]*)/i.exec(s);
  if (!authority || authority[1].includes('@') || u.protocol !== 'https:' || !['auth.openai.com','chatgpt.com'].includes(u.hostname) || u.username || u.password || (u.port && u.port !== '443')) fail('invalid_url');
  return s;
}
async function requestCancel(root,slot) {
  const dir = path.join(root,'.lock'), owner = readLockOwner(dir);
  if (!owner || owner.command !== 'login' || owner.slot !== slot || processStatus(owner.pid) !== 'alive') fail('busy');
  const marker = path.join(dir,'cancel'); assertPath(marker);
  try { fs.writeFileSync(marker,owner.nonce,{flag:'wx'}); } catch(e) { if (e.code !== 'EEXIST') fail('busy'); }
  const end = Date.now() + 5000;
  while (Date.now() < end) { await new Promise(r => setTimeout(r,50)); if (!fs.existsSync(dir)) return; }
  fail('busy');
}
async function run(command,slot,options = {}) {
  const emit = options.emit || (event => process.stdout.write(JSON.stringify(event)+'\n'));
  let lock, rpc, keepLock = false, timer, watch;
  let phase = 'prepare';
  const abort = new AbortController();
  const externalAbort = () => abort.abort(new SafeError('cancelled'));
  if (options.signal) { if (options.signal.aborted) externalAbort(); else options.signal.addEventListener('abort',externalAbort,{once:true}); }
  try {
    if (!['list','login','query','confirm','cancel','discover','bind-current','unbind'].includes(command) || (['list','discover'].includes(command) ? slot !== undefined : !SLOTS.includes(slot))) fail('invalid_argument');
    const base = options.root || (process.env.LOCALAPPDATA && path.join(process.env.LOCALAPPDATA,'CodexQuotaTray','accounts'));
    if (!base) fail('missing_environment');
    const root = path.resolve(base);
    const checkedReparse = new Set();
    const initialPaths = [root,...SLOTS.map(s => path.join(root,'home-'+s)),path.join(root,'accounts.json'),path.join(root,'.lock')];
    if (command !== 'list') initialPaths.push(path.join(root,'.lock-recovery'));
    if (SLOTS.includes(slot)) {
      initialPaths.push(path.join(root,'home-'+slot,'config.toml'),path.join(root,'home-'+slot,'auth.json'));
    }
    rejectWindowsReparse(initialPaths, checkedReparse);
    if (command === 'list') {
      // A single open sees either the old or new complete snapshot across rename.
      // Never create the store, recover a lock, or inspect credentials here.
      assertPath(path.join(root,'.lock'));
      const state = parseState(readSnapshot(root));
      emit({event:'result',ok:true,accounts:SLOTS.map(s => {
        const x = state.accounts[s], candidate = candidateOf(x), item = {slot:s,connected:!!(x && x.connected),pending:!!candidate};
        if (x && x.connected) {
          item.emailMask = x.identity.emailMask;
          item.plan = x.identity.plan;
          if (x.confirmedAt > 0) item.confirmedAt = x.confirmedAt;
        }
        if (x) {
          item.identity = publicIdentity(x.identity);
          item.source = sourceOf(x);
          if (candidate && x.connected) {
            item.candidateIdentity = publicIdentity(candidate.identity);
            item.candidateSource = sourceOf(candidate);
          }
        }
        return item;
      })}); return;
    }
    ensureDirectory(root);
    // All writes and credential operations remain globally serialized.
    try { lock = acquire(root,command,slot); }
    catch(e) { if (!(e instanceof SafeError) || e.code !== 'busy' || command !== 'cancel') throw e; await requestCancel(root,slot); lock = acquire(root,command,slot); }
    lock.snapshot = readSnapshot(root);
    const state = parseState(lock.snapshot), entry = state.accounts[slot];
    // Check the identity displayed by the dialog under the same store lock as the write.
    const expected = options.expectedBinding || process.env.QUOTA_EXPECTED_BINDING;
    if (expected && ['confirm','cancel','unbind'].includes(command)) {
      const target = command === 'unbind' ? entry : candidateOf(entry);
      const id = target && target.identity;
      if (!id || crypto.createHash('sha256').update(id.userId + '\n' + id.accountId).digest('base64') !== expected)
        fail('identity_mismatch');
    }
    if (command === 'cancel') {
      if (entry) {
        if (entry.connected) delete entry.candidate; else delete state.accounts[slot];
        saveState(root,state,lock);
      }
      emit({event:'result',ok:true,slot}); return;
    }
    if (command === 'unbind') {
      // Removes the binding record only; credential files stay untouched so an
      // accidental unbind never destroys another account's saved sign-in.
      if (!entry || !entry.connected) fail('not_connected');
      delete state.accounts[slot];
      saveState(root,state,lock);
      emit({event:'result',ok:true,slot}); return;
    }
    if (command === 'query' && (!entry || !entry.connected)) fail('not_connected');
    const candidate = candidateOf(entry);
    if (command === 'confirm' && !candidate) fail('no_candidate');
    const selected = command === 'confirm' ? candidate : entry;
    const useCurrent = ['discover','bind-current'].includes(command) || (command !== 'login' && sourceOf(selected) === 'current');
    const newHome = command === 'login' && entry && entry.connected ? 'home-' + slot + '-' + crypto.randomBytes(16).toString('hex') : null;
    const home = useCurrent ? (['discover','bind-current'].includes(command) ? currentLocation(options) : assertPath(selected.currentHome)) : path.join(root,newHome || (selected && selected.home) || 'home-'+slot);
    if (useCurrent) {
      rejectWindowsReparse([home], checkedReparse);
      if (!fs.existsSync(home) || !fs.statSync(home).isDirectory()) fail('auth_failed');
    } else {
      const others = SLOTS.filter(s => s !== slot).map(s => path.join(root,'home-'+s));
      ensureDirectory(home);
      for (const other of others) assertPath(other);
      rejectWindowsReparse([home,...others,path.join(home,'config.toml'),path.join(home,'auth.json'),path.join(root,'accounts.json'),lock.dir], checkedReparse);
      const realHome = fs.realpathSync(home).toLowerCase();
      for (const other of others) if (fs.existsSync(other) && realHome === fs.realpathSync(other).toLowerCase()) fail('unsafe_path');
      ensureConfig(home);
      assertNoPlaintext(home);
    }
    const checkPlaintext = () => { if (!useCurrent) assertNoPlaintext(home); };
    const saveCandidate = found => {
      if (duplicate(state,slot,found)) fail('duplicate_account');
      if (abort.signal.aborted || cancelled(lock)) fail('cancelled');
      const next = {connected:false,identity:found};
      if (useCurrent) { next.source = 'current'; next.currentHome = home; }
      else if (newHome || (selected && selected.home)) next.home = newHome || selected.home;
      if (entry && entry.connected) { delete next.connected; entry.candidate = next; }
      else state.accounts[slot] = next;
      saveState(root,state,lock);
      emit({event:'candidate',ok:true,slot,source:sourceOf(next),identity:publicIdentity(found)});
    };
    const exe = options.exe || process.env.CODEX_CLI_PATH;
    if (!exe || typeof exe !== 'string') fail('missing_environment');
    if (abort.signal.aborted) fail('cancelled');
    timer = setTimeout(() => abort.abort(new SafeError('timeout')), options.timeoutMs || (command === 'login' ? 180000 : 25000));
    watch = setInterval(() => { try { if (cancelled(lock)) abort.abort(new SafeError('cancelled')); } catch (_) { abort.abort(new SafeError('unsafe_path')); } },100);
    updateOwner(lock,'starting',null);
    rpc = new Rpc(exe,home,options.spawn || childProcess.spawn,abort.signal,useCurrent);
    if (validPid(rpc.proc.pid)) updateOwner(lock,'running',rpc.proc.pid);
    phase = 'initialize';
    await rpc.init();
    if (command === 'discover' || command === 'bind-current') {
      const found = await identity(rpc);
      if (abort.signal.aborted || cancelled(lock)) fail('cancelled');
      if (command === 'discover') emit({event:'result',ok:true,source:'current',identity:publicIdentity(found)});
      else saveCandidate(found);
      return;
    }
    if (command === 'login') {
      // Existing connected credentials remain untouched in their original home.
      const started = await rpc.call('account/login/start',{type:'chatgpt'});
      if (started.type !== 'chatgpt' || !safeId(started.loginId)) fail('invalid_response');
      emit({event:'login',slot,authUrl:validateUrl(started.authUrl)});
      const done = await rpc.notification();
      if (!done || done.loginId !== started.loginId || done.success !== true) fail('auth_failed');
      const found = await identity(rpc);
      checkPlaintext();
      saveCandidate(found); return;
    }
    phase = 'identity_before';
    const before = command === 'query' ? await queryIdentity(rpc,selected.identity) : await identity(rpc);
    checkPlaintext();
    if (!same(before,selected.identity)) fail('identity_mismatch');
    if (command === 'confirm') {
      if (duplicate(state,slot,before)) fail('duplicate_account');
      if (abort.signal.aborted || cancelled(lock)) fail('cancelled');
      const confirmed = {connected:true,identity:before,confirmedAt:Math.max(Date.now(), (entry.confirmedAt || 0) + 1)};
      readSource(selected,confirmed,slot);
      state.accounts[slot] = confirmed; saveState(root,state,lock);
      emit({event:'result',ok:true,slot,source:sourceOf(confirmed),identity:publicIdentity(before),confirmedAt:confirmed.confirmedAt}); return;
    }
    phase = 'rate_limits';
    const skipDetails = process.env.CODEX_QUOTA_CREDIT_DETAILS === '0';
    let limits;
    try {
      limits = await rpc.call('account/rateLimits/read', skipDetails ? { excludeResetCreditDetails: true } : {});
    } catch (err) {
      if (skipDetails && err instanceof SafeError && err.rpcCode === -32602) {
        limits = await rpc.call('account/rateLimits/read', {});
      } else {
        throw err;
      }
    }
    const sampledAt = Date.now();
    if (limits.accountId != null && limits.accountId !== before.accountId) fail('identity_mismatch');
    const main = codexRateLimits(limits);
    const primary = win(main.primary), secondary = win(main.secondary);
    if (!primary && !secondary) fail('invalid_response');
    const resetCredits = parseResetCredits(limits.rateLimitResetCredits,sampledAt);
    phase = 'identity_after';
    const usagePlan = plan(main.planType);
    const usageIsPro = usagePlan.toLowerCase() === 'pro';
    // A newer, verified non-Pro reading invalidates any old Pro binding.
    // A concrete tier from this query needs no extra account/read.
    const verified = plan(process.env.CODEX_QUOTA_VERIFIED_PLAN);
    const previous = verified || entry.identity.plan;
    // Revisit a still-unresolved tier on a full read. Light polls stay on the fast path.
    const checkTier = usageIsPro && previous && (previous.toLowerCase() !== 'pro' || (verified && !skipDetails)) &&
      !specificPro(previous) && !(before.plan && specificPro(before.plan));
    // Older responses can lack their own account ID. Keep the full identity
    // verification in that case rather than treating a sparse reply as proof.
    const after = limits.accountId == null || checkTier ? await identity(rpc) : await queryIdentity(rpc,entry.identity);
    checkPlaintext();
    if (!same(before,after) || !same(after,entry.identity)) fail('identity_mismatch');
    // Either identity check may have read a specific tier. A binding cannot verify it.
    const liveTier = usageIsPro && [after.plan,before.plan].find(p => p && specificPro(p));
    const genericPro = usageIsPro && !liveTier;
    const livePlan = liveTier || (after.plan ?? before.plan);
    const fallback = livePlan ?? entry.identity.plan;
    const useUsagePlan = !!usagePlan && !(usageIsPro && specificPro(fallback));
    after.plan = useUsagePlan ? usagePlan : fallback;
    const planFromBinding = !useUsagePlan && livePlan === undefined;
    const out = {event:'result',ok:true,slot,identity:publicIdentity(after),planFromBinding,genericPro,primary,secondary,at:sampledAt};
    if (resetCredits) out.resetCredits = resetCredits;
    emit(out);
  } catch(e) {
    let code = e instanceof SafeError && ERRORS[e.code] ? e.code : 'storage_error';
    if (command !== 'query' && (code === 'codex_transport_closed' || code === 'rate_limited')) code = 'server_error';
    const out = {event:'result',ok:false}; if (SLOTS.includes(slot)) out.slot = slot;
    out.code = code; out.error = ERRORS[code];
    if (command === 'query') {
      out.failedPhase = phase;
      if (e instanceof SafeError && ['initialize','account/read','accountSession/list','account/rateLimits/read'].includes(e.rpcMethod)) {
        out.failedMethod = e.rpcMethod;
        if (Number.isSafeInteger(e.rpcCode) && e.rpcCode >= -32768 && e.rpcCode <= 599) out.rpcCode = e.rpcCode;
      }
    }
    emit(out);
  } finally {
    clearTimeout(timer); clearInterval(watch);
    if (rpc && !await rpc.close()) keepLock = true;
    if (lock && !keepLock) release(lock);
    if (options.signal) options.signal.removeEventListener('abort',externalAbort);
  }
}
module.exports = {run};
if (require.main === module) {
  const args = process.argv.slice(2), controller = new AbortController();
  if (args.length > 2) { process.stdout.write(JSON.stringify({event:'result',ok:false,code:'invalid_argument',error:ERRORS.invalid_argument})+'\n'); }
  else {
    let input = ''; process.stdin.setEncoding('utf8');
    process.stdin.on('data',chunk => { input += chunk; if (input.length > 4096) { controller.abort(); return; } let i; while ((i = input.indexOf('\n')) >= 0) { const line = input.slice(0,i); input = input.slice(i+1); try { const m = JSON.parse(line); if (m && m.action === 'cancel') controller.abort(); } catch (_) {} } });
    process.stdin.on('end',() => { if (args[0] === 'login') controller.abort(); });
    process.stdin.on('error',() => controller.abort());
    run(args[0],args[1],{signal:controller.signal}).then(() => { process.stdin.pause(); }).catch(() => { process.stdout.write(JSON.stringify({event:'result',ok:false,code:'storage_error',error:ERRORS.storage_error})+'\n'); process.stdin.pause(); });
  }
}
