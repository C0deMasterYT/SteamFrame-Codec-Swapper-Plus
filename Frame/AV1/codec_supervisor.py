"""Bounded paired-codec service. Password enters stdin once; never saved.

Only exact-build temporary client mounts/decoder changes are supported. UI
requests are fixed codec operations; this is not an arbitrary command broker.
"""
import argparse,base64,ctypes as c,json,os,pathlib,queue,re,shlex,subprocess,sys,threading,time,uuid,zlib

MODES=('HEVC','AV1','H.264')
AV1_MAX_MBPS=480
LEGACY_AV1_MAX_MBPS=200
# Stream settings a paired session changes. HEVC restores the values found before the session.
HOST_KEYS=('targetBandwidth','recommendedBandwidthMbit','automaticBandwidth','allowMultipleLinks','automaticStreamFormatWidth','streamFormatWidth')
SOFT_LIMIT=90*60
# The Frame root helper exits two hours after authentication; restore well before that.
ROOT_LIFETIME=7200;RESTORE_MARGIN=300
kernel=c.WinDLL('kernel32',use_last_error=True)
kernel.CreateToolhelp32Snapshot.argtypes=[c.c_uint32,c.c_uint32];kernel.CreateToolhelp32Snapshot.restype=c.c_void_p
kernel.OpenProcess.argtypes=[c.c_uint32,c.c_int,c.c_uint32];kernel.OpenProcess.restype=c.c_void_p
kernel.QueryFullProcessImageNameW.argtypes=[c.c_void_p,c.c_uint32,c.c_wchar_p,c.POINTER(c.c_uint32)]
kernel.WaitForSingleObject.argtypes=[c.c_void_p,c.c_uint32];kernel.WaitForSingleObject.restype=c.c_uint32
kernel.CloseHandle.argtypes=[c.c_void_p]
class PROCESSENTRY32W(c.Structure):
 _fields_=[('dwSize',c.c_uint32),('cntUsage',c.c_uint32),('th32ProcessID',c.c_uint32),('th32DefaultHeapID',c.c_size_t),
  ('th32ModuleID',c.c_uint32),('cntThreads',c.c_uint32),('th32ParentProcessID',c.c_uint32),('pcPriClassBase',c.c_long),
  ('dwFlags',c.c_uint32),('szExeFile',c.c_wchar*260)]
kernel.Process32FirstW.argtypes=kernel.Process32NextW.argtypes=[c.c_void_p,c.POINTER(PROCESSENTRY32W)]
def process_paths(name):
 """(pid, image path) of running processes with this file name, without starting a shell."""
 snapshot=kernel.CreateToolhelp32Snapshot(2,0)
 if not snapshot or snapshot==c.c_void_p(-1).value:raise RuntimeError('Process inventory unavailable')
 entry=PROCESSENTRY32W();entry.dwSize=c.sizeof(entry);matches=[]
 try:
  more=kernel.Process32FirstW(snapshot,c.byref(entry))
  while more:
   if entry.szExeFile.lower()==name.lower():matches.append(entry.th32ProcessID)
   more=kernel.Process32NextW(snapshot,c.byref(entry))
 finally:kernel.CloseHandle(snapshot)
 result=[]
 for pid in matches:
  handle=kernel.OpenProcess(0x1000,0,pid)
  if not handle:continue
  try:
   size=c.c_uint32(32768);path=c.create_unicode_buffer(size.value)
   if kernel.QueryFullProcessImageNameW(handle,0,path,c.byref(size)):result.append((pid,path.value))
  finally:kernel.CloseHandle(handle)
 return result
class ProcessWatch:
 """Holds one process handle, so exit detection is a wait check and immune to PID reuse."""
 def __init__(self,pid):
  self.handle=kernel.OpenProcess(0x101000,0,pid)
  if not self.handle:raise RuntimeError('SteamVR exited during startup.')
 def alive(self):return bool(self.handle) and kernel.WaitForSingleObject(self.handle,0)==0x102
 def close(self):
  if self.handle:kernel.CloseHandle(self.handle);self.handle=None
def validate_request(value):
 if value.get('protocol_version')!=1:raise ValueError('Unsupported request version')
 identifier=str(uuid.UUID(value['id']))
 if identifier!=value['id']:raise ValueError('Noncanonical request ID')
 action=value.get('action')
 if action not in ('switch','close'):raise ValueError('Unknown codec action')
 if action=='switch':validate_mode(value.get('codec'),value.get('target_mbps'),value.get('fps'))
 return identifier,action
def av1_gop_seconds(raw,stock72):
 if not stock72:return 1
 if raw not in ('1','2','3'):raise ValueError('CODECSWAPPER_AV1_GOP_SECONDS must be 1, 2 or 3.')
 return int(raw)
def validate_output_depth(raw,stock72):
 if type(raw) is not int or raw not in (8,10) or (not stock72 and raw!=8):
  raise ValueError('10-bit output is experimental and requires the stock 7.2 path.')
 return raw
def validate_mode(codec,target,fps):
 maximum=AV1_MAX_MBPS if codec=='AV1' else 500
 if codec not in MODES or type(target) is not int or not 25<=target<=maximum or type(fps) is not int or fps not in (90,120):
  raise ValueError('Unsupported codec, bitrate or refresh rate')
def creation_epoch():
 win=c.WinDLL('kernel32',use_last_error=True);win.GetCurrentProcess.restype=c.c_void_p
 win.GetProcessTimes.argtypes=[c.c_void_p,c.c_void_p,c.c_void_p,c.c_void_p,c.c_void_p]
 values=[c.c_uint64() for _ in range(4)]
 if not win.GetProcessTimes(win.GetCurrentProcess(),*[c.byref(v) for v in values]):raise RuntimeError('Owner identity unavailable')
 return values[0].value/10000000-11644473600
def atomic_json(path,value):
 temporary=path.with_name(path.name+'.'+uuid.uuid4().hex+'.tmp')
 try:
  temporary.write_text(json.dumps(value),encoding='utf-8')
  # A short-lived Windows reader can omit FILE_SHARE_DELETE. Do not lose the
  # service heartbeat permanently because one atomic replacement races it.
  for attempt in range(10):
   try:os.replace(temporary,path);return
   except PermissionError:
    if attempt==9:raise
    time.sleep(.02)
 finally:temporary.unlink(missing_ok=True)
def configure_root_input(pipe):
 """SSH/sudo and the root helper share stdin; send LF, never Windows CRLF."""
 pipe.reconfigure(newline='\n')
def paired_target(host,stock72):
 """Use only the paired address chosen in Frame connection. Legacy trials stay on the dongle."""
 if type(host) is not str or not re.fullmatch(r'[A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?',host) or '..' in host:
  raise ValueError('Use the paired Frame address')
 if not stock72 and host!='10.35.78.1':raise ValueError('The legacy trial needs the paired dongle')
 return 'steamos@'+host
def paired_options(config):
 known=config['ssh_known_hosts'].replace('\\','/')
 if any(c in known for c in '"\r\n'):raise ValueError('Invalid paired host key path')
 return ['-F','NUL','-i',config['ssh_key'],'-o','IdentitiesOnly=yes','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes',
  '-o','UserKnownHostsFile="'+known+'"','-o','GlobalKnownHostsFile=NUL','-o','ConnectTimeout=5','-o','ConnectionAttempts=1']
def root_stderr_category(line):
 """Classify known SSH/sudo/helper errors without recording remote text or credentials."""
 value=line.casefold()
 if 'host key verification failed' in value or 'remote host identification has changed' in value:return 'SSH host key verification failed'
 if 'permission denied (' in value or 'no supported authentication methods' in value:return 'SSH key authentication rejected'
 if 'could not resolve hostname' in value:return 'SSH address did not resolve'
 if 'connection timed out' in value:return 'SSH connection timed out'
 if 'connection refused' in value:return 'SSH connection refused'
 if 'no route to host' in value or 'network is unreachable' in value:return 'SSH route unavailable'
 if 'sorry, try again' in value or 'incorrect password' in value or 'authentication failure' in value:return 'sudo authentication rejected'
 if 'a password is required' in value or 'no password was provided' in value or 'unable to read password' in value:return 'sudo password input failed'
 if 'not in the sudoers' in value or 'not allowed to execute' in value:return 'sudo authorization rejected'
 if 'blockingioerror' in value or 'resource temporarily unavailable' in value:return 'Frame helper lock may be busy'
 if 'syntaxerror' in value or 'unterminated quoted string' in value or 'unexpected eof' in value:return 'remote command or helper syntax error'
 if 'argument list too long' in value:return 'remote command too long'
 if 'command not found' in value or 'no such file or directory' in value or 'filenotfounderror' in value:return 'remote command or file unavailable'
 if 'patched vrlink still running' in value:return 'patched VRLink did not exit'
 if 'umount failed' in value:return 'temporary VRLink unmount failed'
 if 'temporary mount remains' in value:return 'temporary VRLink mount remains'
 if 'unexpected vrlink mount' in value:return 'unexpected VRLink mount or fingerprint'
 if 'broken pipe' in value or 'connection reset' in value or 'connection closed' in value:return 'SSH connection ended unexpectedly'
 if 'traceback' in value:return 'remote Python helper exception'
 if value.strip():return 'other SSH/sudo stderr output (not recorded)'
 return None
def diagnostic_error(error):
 # Keep useful typed diagnostics; never dump arbitrary exception reprs or
 # paired subprocess arguments (they may include authentication context).
 if isinstance(error,RuntimeError):return str(error)[:900]
 if isinstance(error,json.JSONDecodeError):return f'Invalid JSON at line {error.lineno}, column {error.colno}'
 if isinstance(error,KeyError) and len(error.args)==1 and isinstance(error.args[0],str) and re.fullmatch(r'[A-Za-z0-9_]{1,80}',error.args[0]):return 'Missing response field: '+error.args[0]
 if isinstance(error,subprocess.TimeoutExpired):return 'Paired command timed out'
 if isinstance(error,OSError):return type(error).__name__+' (errno '+str(error.errno)+')'
 return type(error).__name__
def host_values(driver):return {key:driver[key] for key in HOST_KEYS if key in driver}
def host_original(current,saved):
 """The user's stream settings. A session that ended before restoring leaves its own values
 in SteamVR; reuse its saved originals only while SteamVR still holds exactly those values."""
 if isinstance(saved,dict) and saved.get('protocol_version')==1 and isinstance(saved.get('original'),dict) and \
    saved.get('applied') is not None and saved.get('applied')==current and set(saved['original'])<=set(HOST_KEYS):return dict(saved['original'])
 return dict(current)
def stream_options(config):
 """Separate the Steam Link target from the AV1 Main 6.1 encoder budget."""
 auto=config.get('automatic_bandwidth',False)
 links=config.get('allow_multiple_links')
 manual=config.get('manual_mbps',config['target_mbps'])
 if type(auto) is not bool or (links is not None and type(links) is not bool):
  raise ValueError('Invalid automatic bandwidth or Multi-link option')
 if type(manual) is not int or not 25<=manual<=500:
  raise ValueError('Manual bitrate must be between 25 and 500 Mbps')
 # An integrated session follows the live Steam Link request in either mode.
 # Do not permanently clamp it to whatever the slider said at startup.
 live=config.get('live_bandwidth',False)
 if type(live) is not bool:raise ValueError('Invalid live bandwidth flag')
 if config['target_mbps']!=(AV1_MAX_MBPS if live or auto else min(manual,AV1_MAX_MBPS)):
  raise ValueError('Encoder budget and stream policy disagree')
 return auto,links,manual

def encoder_options(config):
 values={}
 for key,default,lo,hi in (('preset',2,1,7),('vbv_frames',1,1,16),('multipass',0,0,2),('cbr',0,0,1)):
  value=config.get(key,default)
  if type(value) is not int or not lo<=value<=hi:raise ValueError('Invalid AV1 '+key)
  values[key]=value
 return values

def codec_host_values(codec,target,original,stock72=False,automatic=False,links=None,manual=None):
 if stock72:
  values={'automaticBandwidth':automatic,'automaticStreamFormatWidth':False,'streamFormatWidth':1024}
  # Auto belongs to Steam Link. Never seed it from a manual slider or a driver ceiling.
  if not automatic:
   rate=manual if manual is not None else target
   values.update(targetBandwidth=float(rate),recommendedBandwidthMbit=rate)
  if links is not None:values['allowMultipleLinks']=links
  return values
 width=original.get('streamFormatWidth',1536)
 return {'targetBandwidth':float(target),'recommendedBandwidthMbit':target,'automaticBandwidth':False,'allowMultipleLinks':False,
  'automaticStreamFormatWidth':False,'streamFormatWidth':1024 if codec=='H.264' else width if type(width) is int and 128<=width<=1536 else 1536}

class Supervisor:
 def __init__(self,directory,config):
  validate_mode(config['initial_codec'],config['target_mbps'],config['fps'])
  if config.get('protocol_version')!=1:raise ValueError('Invalid protocol version')
  self.directory=directory.resolve();self.directory.mkdir(parents=True,exist_ok=True)
  self.requests=self.directory/'requests';self.requests.mkdir(exist_ok=True)
  # This AV1 companion is packaged in CodecLab/AV1, independently of the legacy H.264 service.
  self.package=pathlib.Path(__file__).resolve().parent
  self.backend=self.package/'Backend';self.config=config
  self.stock72=(self.package/'root_stock72.py').is_file()
  self.destination=paired_target(config.get('ssh_host'),self.stock72)
  self.stream_options=stream_options(config) if self.stock72 else (False,False,config['target_mbps'])
  self.encoder_options=encoder_options(config if self.stock72 else {})
  self.gop_seconds=av1_gop_seconds(str(config.get('gop_seconds',os.environ.get('CODECSWAPPER_AV1_GOP_SECONDS','1'))),self.stock72)
  self.output_bit_depth=validate_output_depth(config.get('output_bit_depth',8),self.stock72)
  if self.stock72 and (config['initial_codec']!='AV1' or config['fps']!=90 or config['target_mbps']>AV1_MAX_MBPS):raise ValueError('Stock 7.2 trial requires AV1 at 90 Hz and at most 480 Mbps')
  if not self.stock72 and config['initial_codec']=='AV1' and config['target_mbps']>LEGACY_AV1_MAX_MBPS:raise ValueError('Legacy AV1 trial remains capped at 200 Mbps')
  for name in ('ssh_key','ssh_known_hosts'):
   path=pathlib.Path(config[name]);
   if not path.is_absolute() or not path.is_file():raise ValueError('Paired SSH files are unavailable')
  windows=pathlib.Path(os.environ['SystemRoot'])/'System32'
  self.ssh=windows/'OpenSSH/ssh.exe';self.scp=windows/'OpenSSH/scp.exe'
  self.options=paired_options(config)
  self.steam=pathlib.Path(config.get('steam_root',r'C:\Program Files (x86)\Steam')).resolve()
  self.vr=pathlib.Path(config.get('steamvr_root',str(self.steam/'steamapps/common/SteamVR'))).resolve()/'bin/win64'
  if not (self.steam/'steam.exe').is_file() or not (self.vr/'vrserver.exe').is_file():raise ValueError('SteamVR installation unavailable')
  self.pid=0;self.watch=None;self.root=None;self.root_started=0;self.authenticated=False;self.root_replies=queue.Queue();self.stopping=False
  self.root_stderr_categories=set();self.root_stderr_lock=threading.Lock();self.root_stderr_thread=None;self.root_startup_noise=0
  # True while a non-HEVC codec is active or a switch may have left partial changes.
  self.av1_reservation=None
  self.experimental=False;self.restart_on_close=True;self.restoration_confirmed=False
  self.recovery_errors=[];self.root_exit_code=None
  self.mutex=threading.Lock()
  self.status={'protocol_version':1,'owner_pid':os.getpid(),'owner_created_epoch':creation_epoch(),'updated_epoch':time.time(),
   'state':'starting','active_codec':'Unknown','supervisor_revision':'paired-ssh-v3','message':'Starting the paired codec session.','operation_id':'',
   'last_result':None,'target_mbps':config['target_mbps'],'fps':config['fps'],'gop_seconds':self.gop_seconds,'output_bit_depth':self.output_bit_depth,'stream_pid':0,'maximum_h264_mbps':500}
  self.status.update(live_bandwidth=self.stock72 and config.get('live_bandwidth',False),automatic_bandwidth=self.stream_options[0],allow_multiple_links=self.stream_options[1],
   manual_mbps=self.stream_options[2],encoder_options=self.encoder_options)
  self.host_path=self.directory/'host-original.json';self.host_state=None
  self.phase='initialization'
  self.original_frame_rate=None
  self.original_preferred_refresh_present=False
  self.original_preferred_refresh=None
  self.stop_heartbeat=threading.Event()
 def update(self,**values):
  with self.mutex:
   self.status.update(values);self.status['updated_epoch']=time.time();atomic_json(self.directory/'status.json',self.status)
 def heartbeat(self):
  while not self.stop_heartbeat.wait(1):
   try:self.update()
   except OSError:pass # Leave the status stale and retry; never report false readiness.
 def command(self,args,input=None,timeout=30):
  p=subprocess.run(list(map(str,args)),input=input,capture_output=True,text=True,timeout=timeout,creationflags=subprocess.CREATE_NO_WINDOW)
  if p.returncode:raise RuntimeError('A paired codec command failed; check connection and installation.')
  return p.stdout.strip()
 def frame(self,script,timeout=12):return self.command([self.ssh,*self.options,self.destination,'python3 -'],input=script,timeout=timeout)
 def cef(self,which):
  expression=(self.package/(which+'_stream.js')).read_text()
  script=(self.package/'frame_cef_stdio.py').read_text().replace('__EXPRESSION_BASE64__',base64.b64encode(expression.encode()).decode())
  result=json.loads(self.frame(script,20))
  if not isinstance(result,dict) or result.get('error'):raise RuntimeError('Frame stream command failed.')
  return result
 def powershell(self,code,timeout=30):return self.command(['powershell.exe','-NoProfile','-Command',code],timeout=timeout)
 def server_pid(self):
  # Values are fixed installation paths, not text from IPC requests.
  prefix=str(self.vr).lower()+'\\'
  for pid,path in process_paths('vrserver.exe'):
   if path.lower().startswith(prefix):return pid
  return 0
 def server_alive(self):return bool(self.watch) and self.watch.alive()
 def stop_server(self):
  prefix=(str(self.vr)+'\\').replace("'","''")
  self.powershell("$ErrorActionPreference='Stop'; $matches=@(Get-Process vrserver,vrcompositor,vrmonitor -ErrorAction SilentlyContinue | Where-Object {$_.Path -and $_.Path.StartsWith('"+prefix+"',[StringComparison]::OrdinalIgnoreCase)}); foreach($item in $matches){Stop-Process -Id $item.Id -ErrorAction Stop}; exit 0")
  if self.watch:self.watch.close();self.watch=None
  self.pid=0
 def root_error_context(self):
  # Only fixed classifications and counts enter status.json, never remote stdout/stderr.
  with self.root_stderr_lock:categories=sorted(self.root_stderr_categories)
  return (' Startup lines ignored: '+str(self.root_startup_noise)+'.' if self.root_startup_noise else '')+(' SSH/sudo diagnostics: '+', '.join(categories)+'.' if categories else '')
 def root_receive(self,timeout=50,greeting=False):
  deadline=time.monotonic()+timeout
  while True:
   remaining=deadline-time.monotonic()
   if remaining<=0:raise RuntimeError('Frame administrator response timed out.'+self.root_error_context())
   try:value=self.root_replies.get(timeout=remaining)
   except queue.Empty:raise RuntimeError('Frame administrator response timed out.'+self.root_error_context()) from None
   if value is None:
    if self.root_stderr_thread:self.root_stderr_thread.join(timeout=.25)
    raise RuntimeError('Frame administrator session ended before the expected response.'+self.root_error_context())
   if len(value)>65536:raise RuntimeError('Frame administrator response exceeded the protocol limit.')
   clean=value.strip()
   if not clean:
    if greeting:self.root_startup_noise+=1
    if self.root_startup_noise>32:raise RuntimeError('Excessive SSH startup output.'+self.root_error_context())
    continue
   try:response=json.loads(clean)
   except json.JSONDecodeError:
    # Login shell banners and blank lines are not protocol responses. Ignore
    # bounded plain-text startup chatter, not malformed JSON or post-handshake errors.
    if greeting and not clean.startswith(('{','[')):
     self.root_startup_noise+=1
     if self.root_startup_noise>32:raise RuntimeError('Excessive SSH startup output.'+self.root_error_context())
     continue
    raise RuntimeError('Unexpected non-JSON Frame administrator response.'+self.root_error_context()) from None
   if not isinstance(response,dict):raise RuntimeError('Invalid Frame administrator response shape.')
   return response
 def action(self,name,timeout=50):
  try:self.root.stdin.write(json.dumps({'action':name})+'\n');self.root.stdin.flush()
  except (OSError,ValueError):raise RuntimeError('Frame administrator input pipe closed.'+self.root_error_context()) from None
  response=self.root_receive(timeout)
  if response.get('ok') is not True:raise RuntimeError('Frame '+name+' rejected: '+str(response.get('error','Frame rejected codec operation.')))
  return response['result']
 def authenticate(self,password):
  self.phase='Frame staging and authentication'
  if self.stock72:
   # Send the fixed audited helper as code to the authenticated root Python
   # process. No user-writable remote script or module is staged.
   encoded=base64.b64encode(zlib.compress((self.package/'root_stock72.py').read_bytes(),9)).decode('ascii')
   root_command="sudo -k -S -p '' /usr/bin/python3 -c "+shlex.quote("import base64,zlib;exec(zlib.decompress(base64.b64decode("+repr(encoded)+")))")
  else:
   self.command([self.ssh,*self.options,'steamos@10.35.78.1',
    'mkdir -p /tmp/steam-frame-av1-lab-20261011/iris-7.0-frame-candidate'])
   self.command([self.scp,*self.options,self.package/'root_session.py',
    'steamos@10.35.78.1:/tmp/steam-frame-av1-lab-20261011/root_session.py'])
   self.command([self.scp,*self.options,self.package/'Assets/steam-frame-av1-lab.ko',
    'steamos@10.35.78.1:/tmp/steam-frame-av1-lab-20261011/iris-7.0-frame-candidate/steam-frame-av1-lab.ko'])
   root_command="sudo -k -S -p '' /usr/bin/python3 /tmp/steam-frame-av1-lab-20261011/root_session.py"
  self.root_started=time.monotonic()
  self.root=subprocess.Popen([str(self.ssh),'-T',*self.options,self.destination,root_command],
   stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8',errors='replace',creationflags=subprocess.CREATE_NO_WINDOW)
  configure_root_input(self.root.stdin)
  def replies():
   try:
    for line in self.root.stdout:self.root_replies.put(line)
   finally:self.root_replies.put(None)
  def diagnostics():
   for line in self.root.stderr:
    category=root_stderr_category(line)
    if category:
     with self.root_stderr_lock:self.root_stderr_categories.add(category)
  self.root_stderr_thread=threading.Thread(target=diagnostics,daemon=True)
  self.root_stderr_thread.start()
  threading.Thread(target=replies,daemon=True).start()
  try:self.root.stdin.write(password+'\n');self.root.stdin.flush()
  except (OSError,ValueError):raise RuntimeError('Frame administrator password input pipe closed.'+self.root_error_context()) from None
  finally:password=None
  self.phase='Frame administrator handshake'
  greeting=self.root_receive(15,greeting=True)
  if greeting.get('root_ready') is not True or bool(greeting.get('stock_driver_path'))!=self.stock72:raise RuntimeError('Frame administrator session did not match the packaged trial.')
  self.phase='Frame stock inventory'
  inventory=self.action('inventory')
  expected_stock='8ccabd2192c6988cd939be8e9adaefd7fa96b240cfe4fa7e0809fda6ec4cc92f' if self.stock72 else '31addef0c9553d3770b5570487699e96d70271d4073cd6c03b080fdee6ae2153'
  if inventory['current_driver']!='qcom-iris' or inventory['client_sha256']!=expected_stock or inventory['client_trial_active']:
   raise RuntimeError('Another codec trial is active. Restore it before starting this session.')
  self.phase='Frame client preparation'
  self.action('prepare')
  self.authenticated=True
 def frame_rate(self,fps):
  script=(self.package/'frame_rate_remote.py').read_text().replace('__FPS__',str(fps))
  value=json.loads(self.frame(script))
  if self.original_frame_rate is None:
   previous=value.get('previous_display_hz')
   if not isinstance(previous,(int,float)) or min(abs(previous-90),abs(previous-120))>.1:
    raise RuntimeError('Original Frame refresh rate could not be recorded safely.')
   self.original_frame_rate=int(round(previous))
   self.host_state['original_frame_rate']=self.original_frame_rate
   atomic_json(self.host_path,self.host_state)
  if value.get('error') or abs(value['display_hz']-fps)>.1:raise RuntimeError('Frame did not accept the requested display rate.')
 def observe_frame_rate(self):
  # Observe the panel after the paired stream starts, rather than trying
  # to force its native/menu refresh through a local OpenVR preference.
  script=(self.package/'frame_rate_remote.py').read_text().replace('__FPS__','0')
  value=json.loads(self.frame(script,6))
  rate=value.get('display_hz')
  if value.get('error') or not isinstance(rate,(int,float)) or isinstance(rate,bool) or not any(abs(rate-hz)<=.1 for hz in (90,120)):
   raise RuntimeError('Live Frame display rate could not be observed.')
  return int(round(rate))
 def read_settings(self):return json.loads((self.steam/'config/steamvr.vrsettings').read_text(encoding='utf-8-sig'))
 def load_host_state(self):
  # Called while this process holds the owner lock, before any setting changes.
  try:saved=json.loads(self.host_path.read_text(encoding='utf-8'))
  except (OSError,ValueError):saved=None
  settings=self.read_settings();steamvr=settings.get('steamvr',{})
  self.original_frame_rate=None
  self.original_preferred_refresh_present='preferredRefreshRate' in steamvr
  self.original_preferred_refresh=steamvr.get('preferredRefreshRate')
  saved_refresh_active=isinstance(saved,dict) and saved.get('protocol_version')==1 and \
   saved.get('applied_preferred_refresh') is not None and saved.get('applied_preferred_refresh')==steamvr.get('preferredRefreshRate')
  if saved_refresh_active:
   self.original_preferred_refresh_present=bool(saved.get('original_preferred_refresh_present'))
   self.original_preferred_refresh=saved.get('original_preferred_refresh')
   previous_rate=saved.get('original_frame_rate')
   if previous_rate in (90,120):self.original_frame_rate=previous_rate
  current=host_values(settings.get('driver_vrlink',{}))
  original=host_original(current,saved)
  if isinstance(saved,dict) and saved.get('protocol_version')==1 and isinstance(saved.get('applied'),dict) and isinstance(saved.get('original'),dict):
   for key,value in saved['applied'].items():
    if key in HOST_KEYS and key in current and current[key]==value:
     if key in saved['original']:original[key]=saved['original'][key]
     else:original.pop(key,None)
  self.host_state={'protocol_version':1,'original':original,
   'original_preferred_refresh_present':self.original_preferred_refresh_present,
   'original_preferred_refresh':self.original_preferred_refresh,'original_frame_rate':self.original_frame_rate,
   'applied_preferred_refresh':None,'applied':None}
  atomic_json(self.host_path,self.host_state)
 def save_host_settings(self,codec,target,fps):
  if self.server_pid():raise RuntimeError('Stop SteamVR before writing codec settings.')
  path=self.steam/'config/steamvr.vrsettings';data=self.read_settings();driver=data.setdefault('driver_vrlink',{})
  original=self.host_state['original']
  steamvr=data.setdefault('steamvr',{})
  if codec=='HEVC':
   # Restore both the user's driver-link values and the prior SteamVR refresh preference.
   for key,value in (self.host_state.get('applied') or {}).items():
    # A change in Steam Link while the session was live belongs to the user.
    if key not in HOST_KEYS or key not in driver or driver[key]!=value:continue
    if key in original:driver[key]=original[key]
    else:driver.pop(key,None)
   if steamvr.get('preferredRefreshRate')!=self.host_state.get('applied_preferred_refresh'):pass
   elif self.host_state.get('original_preferred_refresh_present'):
    steamvr['preferredRefreshRate']=self.host_state.get('original_preferred_refresh')
   else:
    steamvr.pop('preferredRefreshRate',None)
   atomic_json(path,data)
   self.host_state['applied']=None;self.host_state['applied_preferred_refresh']=None;atomic_json(self.host_path,self.host_state)
  else:
   steamvr['preferredRefreshRate']=fps
   applied=codec_host_values(codec,target,original,getattr(self,'stock72',False),*getattr(self,'stream_options',(False,None,None)))
   # Record the session's values first so an interrupted session can still be restored.
   self.host_state['applied']=applied;self.host_state['applied_preferred_refresh']=fps;atomic_json(self.host_path,self.host_state)
   driver.update(applied);atomic_json(path,data)
 def reserve_av1(self,active):
  # The optional resident H.264 provider checks this session-local event at startup.
  # The OS releases it even if the Python process crashes. No driver registration changes.
  if not hasattr(self,'av1_reservation'):return
  win=c.WinDLL('kernel32',use_last_error=True)
  if active and not self.av1_reservation:
   create=win.CreateEventW;create.restype=c.c_void_p
   create.argtypes=[c.c_void_p,c.c_int,c.c_int,c.c_wchar_p]
   event=create(None,True,True,r'Local\CodecSwapper.Stock72.AV1')
   if not event:raise RuntimeError('Could not reserve the AV1 encoder.')
   self.av1_reservation=event
  elif not active and self.av1_reservation:
   win.CloseHandle.argtypes=[c.c_void_p]
   if not win.CloseHandle(self.av1_reservation):raise RuntimeError('Could not release the AV1 encoder.')
   self.av1_reservation=None
 def start_server(self,codec,target,fps):
  self.reserve_av1(codec=='AV1')
  subprocess.Popen([str(self.steam/'steam.exe'),'-applaunch','250820'],creationflags=subprocess.CREATE_NO_WINDOW)
  deadline=time.monotonic()+25
  while time.monotonic()<deadline:
   pid=self.server_pid()
   if pid:
    if codec=='HEVC':self.pid=pid;self.watch=ProcessWatch(pid);return
    # A non-fixed budget lets SteamVR's own rate updates lower the encoder below the
    # requested ceiling after bad-link events, instead of pinning a rate the link cannot carry.
    p=subprocess.run([str(self.backend/'trial_control.exe'),str(pid),str(self.backend/'SteamFrameAV1Backend.dll'),
     'install',str(target*1000000),str(target*1000000),'0',str(fps),'1' if codec=='AV1' else '2',
     str(getattr(self,'gop_seconds',1) if codec=='AV1' else 1),str(getattr(self,'output_bit_depth',8) if codec=='AV1' else 8),
     *[str(v) for v in getattr(self,'encoder_options',{}).values()]],
     capture_output=True,text=True,timeout=12,creationflags=subprocess.CREATE_NO_WINDOW)
    if not p.returncode:self.pid=pid;self.watch=ProcessWatch(pid);return
    try:
     code=json.loads(p.stdout).get('code')
     if code not in (11,None):raise RuntimeError('PC codec installation rejected; incompatible monitor or encoder.')
    except json.JSONDecodeError:pass
   time.sleep(.1)
  raise RuntimeError('PC codec installation timed out.')
 def stats(self,action='stats'):
  return json.loads(self.command([self.backend/'trial_control.exe',self.pid,self.backend/'SteamFrameAV1Backend.dll',action],timeout=12))
 def sample_output(self):
  # Read counters from the AV1 owner only. No second monitor is installed.
  # Missing evidence expires on the consumer instead of reusing a stale rate.
  state=self.stats()
  if state['pid']!=self.pid:return
  keys=('locks','bytes','errors','average_bps','peak_bps','bitstream_bit_depth','last_frame_bytes','last_frame_avg_qp')
  sample={key:state.get(key,0) for key in keys}
  self.update(output_sample=dict(sample,observed_epoch=time.time(),timestamp=time.monotonic(),pid=self.pid))
 def check_encoder_errors(self,state,codec,target,fps):
  if not state['errors']:return
  # Preserve the counter-only diagnosis before recovery destroys the encoder.
  atomic_json(self.directory/'encoder-failure.json',{'observed_epoch':time.time(),
   'codec':codec,'target_mbps':target,'fps':fps,'encoder':state})
  failure_api=state.get('failure_api') or 'unknown encoder call'
  failure_status=state.get('failure_status',state.get('last_status'))
  detail=state.get('failure_detail') or ''
  raise RuntimeError('Encoder errors after codec change: '+failure_api+' status '+str(failure_status)+
   ', initialization status '+str(state['initialize_status'])+', source '+str(state['width'])+'x'+str(state['height'])+' at '+
   str(state['source_fps_num'])+'/'+str(state['source_fps_den'])+' fps. '+(detail[:300].rstrip(' .')+'. ' if detail else '')+
   'See encoder-failure.json in the codec session directory.')
 def wait_decoder_available(self,initial=None,seconds=20,stop_error=None):
  """Wait for old VRLink and unknown decoder users, not unrelated Steam UI contexts."""
  deadline=time.monotonic()+seconds;receiver=initial;announced=False
  while True:
   if receiver is None:receiver=self.action('inventory')
   users=receiver.get('open_decoder_users');blockers=receiver.get('blocking_decoder_users')
   if not isinstance(users,list) or not isinstance(blockers,list):raise RuntimeError('Frame decoder user inventory unavailable.')
   if not blockers:return receiver
   if not announced:
    self.update(message='Waiting for existing VRLink or unknown decoder users to release.')
    announced=True
   remaining=deadline-time.monotonic()
   if remaining<=0:
    atomic_json(self.directory/'decoder-blockers.json',{'observed_epoch':time.time(),'open_decoder_users':users,'blocking_decoder_users':blockers,'cef_stop_error':stop_error})
    raise RuntimeError('Frame decoder remained in use after '+str(seconds)+' s: '+json.dumps(blockers)[:600]+('. Stop request: '+stop_error if stop_error else ''))
   time.sleep(min(.5,remaining));receiver=None
 def switch(self,codec,target,fps,operation_id=''):
  validate_mode(codec,target,fps)
  if getattr(self,'stock72',False):
   if codec=='H.264':raise RuntimeError('Stock 7.2 trial supports AV1 or stock HEVC only')
   if codec=='AV1' and (fps!=90 or target>AV1_MAX_MBPS):raise RuntimeError('Stock 7.2 AV1 trial requires 90 Hz and at most 480 Mbps')
  elif codec=='AV1' and target>LEGACY_AV1_MAX_MBPS:raise RuntimeError('Legacy AV1 trial remains capped at 200 Mbps')
  depth=getattr(self,'output_bit_depth',8) if codec=='AV1' else 8
  self.update(state='switching',active_codec='Unknown',operation_id=operation_id,last_result=None,
   observed_display_hz=None,message='Reconnecting SteamVR and the Frame with matching codecs.')
  self.experimental=True
  self.phase='stopping stream';stop_error=None
  try:self.cef('stop')
  except Exception as error:stop_error=str(error) if isinstance(error,RuntimeError) else type(error).__name__
  self.stop_server()
  if not getattr(self,'stock72',False):time.sleep(2)
  recovered=self.action('rollback')['inventory']
  if recovered['current_driver']!='qcom-iris' or recovered['client_trial_active']:raise RuntimeError('Stock codec recovery failed.')
  if getattr(self,'stock72',False) and codec=='AV1':
   self.phase='waiting for Frame decoder availability';self.wait_decoder_available(recovered,stop_error=stop_error)
  # On stock 7.2 the native panel can report 120 Hz in the Steam
  # menu even when Windows requests a 90-fps stream. Do not change
  # the headset's display preference; the host source FPS is verified
  # independently below. Legacy driver-switch trials retain their path.
  if not getattr(self,'stock72',False):
   self.phase='Frame display rate';self.frame_rate(fps)
  self.phase='host settings';self.save_host_settings(codec,target,fps)
  self.phase='Frame codec activation'
  if codec=='AV1':
   if not self.action('load-av1').get('bound'):raise RuntimeError('AV1 hardware decoder did not bind.')
   if depth==10:
    self.phase='checking Frame 10-bit capture capabilities'
    formats=self.action('capture-capabilities').get('capture_formats',[])
    if not any(fmt in formats for fmt in ('P010','Q10C')):raise RuntimeError('Stock Iris does not advertise a 10-bit capture format.')
    self.phase='Frame codec activation'
   if not self.action('client-av1').get('mounted'):raise RuntimeError('AV1 client activation failed.')
  elif codec=='H.264':
   if not self.action('client-h264').get('mounted'):raise RuntimeError('H.264 client activation failed.')
  self.phase='host codec activation';self.start_server(codec,target,fps)
  self.phase='starting Frame stream';self.cef('start')
  self.phase='verifying hardware stream'
  deadline=time.monotonic()+20;ready=False
  observation={'observed_epoch':time.time(),'codec':codec,'target_mbps':target,'fps':fps,'output_bit_depth':depth,'step':'inventory'}
  try:
   while time.monotonic()<deadline:
    self.phase='verifying Frame decoder identity';observation['step']='inventory'
    receiver=self.action('inventory')
    stock72=getattr(self,'stock72',False)
    expected='steam-frame-av1-lab' if codec=='AV1' and not stock72 else 'qcom-iris'
    users=receiver['open_decoder_users']
    observation['receiver']={key:receiver.get(key) for key in ('current_driver','client_sha256','client_trial_active','client_codec','open_decoder_users')}
    if stock72 and codec=='AV1':
     users=[user for user in users if user.get('patched_client')]
     if receiver['client_codec']!='AV1' or not receiver['client_trial_active']:raise RuntimeError('Temporary AV1 client mount has disappeared.')
    if stock72 and codec=='HEVC':users=[user for user in users if user.get('decoder_user')=='stock-vrlink']
    if receiver['current_driver']==expected and users:
     if codec=='HEVC':ready=True;break
     self.phase='verifying PC encoder counters';observation['step']='encoder counters'
     state=self.stats();observation['encoder']=state
     self.phase='verifying PC encoder identity';observation['step']='encoder identity'
     identity=self.stats('identity');observation['identity']=identity
     self.check_encoder_errors(state,codec,target,fps)
     if stock72 and any(identity.get(k)!=v for k,v in getattr(self,'encoder_options',{}).items()):
      raise RuntimeError('Installed AV1 encoder settings do not match the selected profile.')
     if stock72 and (identity.get('gop_seconds')!=getattr(self,'gop_seconds',1) or identity.get('gop_frames')!=fps*getattr(self,'gop_seconds',1)):
      raise RuntimeError('Installed encoder GOP does not match requested trial profile.')
     if stock72 and (identity.get('average_bps')!=target*1000000 or identity.get('peak_bps')!=target*1000000):
      raise RuntimeError('Installed encoder bitrate ceiling does not match requested trial profile.')
     if stock72 and (identity.get('input_bit_depth')!=8 or identity.get('output_bit_depth')!=depth):
      raise RuntimeError('Installed encoder bit depth does not match requested trial profile.')
     if depth==10 and state.get('bitstream_bit_depth') not in (None,0,10):
      raise RuntimeError('Encoded AV1 sequence is not 10-bit.')
     if state['initializes'] and state['locks'] and identity['codec']==codec and state['source_fps_num']==fps*state['source_fps_den']:
      self.phase='verifying continuing AV1 encoder output';observation['step']='continuing encoder output'
      before=state['locks'];time.sleep(.5)
      continued=self.stats()
      if continued['locks']>before:
       if depth==10:
        observation['encoder']=continued
        self.check_encoder_errors(continued,codec,target,fps)
        if continued.get('bitstream_bit_depth') not in (None,0,10):raise RuntimeError('Encoded AV1 sequence is not 10-bit.')
        if continued.get('bitstream_bit_depth')!=10:
         observation['step']='waiting for verified AV1 10-bit sequence'
         time.sleep(.5);continue
        self.phase='verifying Frame 10-bit capture';observation['step']='capture format'
        capture=self.action('capture-format')
        observation['capture_observation']=capture
        contexts=[ctx for ctx in capture.get('contexts',[]) if ctx.get('output',{}).get('fourcc')=='AV01']
        observation['capture_10bit_confirmed']=any(ctx.get('capture',{}).get('fourcc') in ('P010','Q10C') for ctx in contexts)
        # Known 8-bit contexts may be awaiting a source-change event. If
        # inspection is unavailable, allow visual inspection but label it.
        if contexts and not observation['capture_10bit_confirmed']:
         time.sleep(.5);continue
       ready=True;break
    time.sleep(.5)
   if not ready:raise RuntimeError('Matching hardware stream did not start or requested AV1 bit depth/capture was not confirmed.')
  except Exception as error:
   observation['error']=diagnostic_error(error)
   raise
  finally:
   observation['ready']=ready;observation['observed_epoch']=time.time()
   try:atomic_json(self.directory/'stream-verification.json',observation)
   except (OSError,AttributeError):pass
  observed_display_hz=None
  message=codec+' connected over the dedicated dongle.'
  if getattr(self,'stock72',False) and codec=='AV1':
   # Encoder source FPS and increasing bitstream locks are hard gates;
   # a panel-rate query is telemetry, not evidence of picture presentation.
   try:observed_display_hz=self.observe_frame_rate()
   except (RuntimeError,OSError,ValueError,TypeError,AttributeError,subprocess.TimeoutExpired):pass
   message=f'AV1 encoder active at {fps} FPS; patched stock decoder client opened. '
   message+=f'Frame reports {observed_display_hz} Hz display refresh. ' if observed_display_hz is not None else 'Frame display refresh unverified. '
   if depth==10:
    message+='10-bit AV1 sequence confirmed; '+('10-bit Iris capture confirmed. ' if observation.get('capture_10bit_confirmed') else 'Iris capture format unverified. ')
    message+='Source remains 8-bit. '
   message+='Verify headset output.'
  self.experimental=codec!='HEVC'
  self.update(state='ready',active_codec=codec,target_mbps=target,fps=fps,stream_pid=self.pid,
   observed_display_hz=observed_display_hz,output_bit_depth=depth,capture_10bit_confirmed=observation.get('capture_10bit_confirmed'),message=message,last_result={'ok':True},operation_id=operation_id)
 def recover_stock72(self,restart=True):
  errors=[]
  if self.experimental:
   try:self.stop_server()
   except Exception as error:errors.append('Stop SteamVR: '+diagnostic_error(error))
   try:self.cef('stop')
   except Exception:pass # The authenticated root rollback still verifies the exact mount.
  try:
   result=self.action('rollback')['inventory']
   if result['current_driver']!='qcom-iris' or result['client_trial_active'] or result.get('client_sha256')!='8ccabd2192c6988cd939be8e9adaefd7fa96b240cfe4fa7e0809fda6ec4cc92f':
    raise RuntimeError('Stock codec restoration could not be confirmed.')
  except Exception as error:errors.append('Frame rollback: '+diagnostic_error(error))
  # Windows settings can be restored even if the SSH link or remote cleanup
  # failed. save_host_settings independently refuses a running vrserver.
  if self.experimental:
   try:self.save_host_settings('HEVC',self.status['target_mbps'],self.status['fps'])
   except Exception as error:errors.append('Windows settings rollback: '+diagnostic_error(error))
   if restart and not errors:
    try:self.start_server('HEVC',self.status['target_mbps'],self.status['fps']);self.cef('start')
    except Exception as error:errors.append('Restart stock stream: '+diagnostic_error(error))
  if errors:raise RuntimeError('; '.join(errors))
  self.experimental=False
 def recover(self,restart=True):
  """Restore the stock Frame client/decoder and the user's HEVC settings.

  SteamVR only needs stopping while an experimental codec is (or may be) active.
  restart=False leaves SteamVR closed, e.g. after the user quit it."""
  if getattr(self,'stock72',False):return self.recover_stock72(restart)
  if self.experimental:
   self.stop_server()
   try:self.cef('stop')
   except Exception:pass
  restored=self.action('rollback')['inventory']
  if restored['current_driver']!='qcom-iris' or restored['client_trial_active']:raise RuntimeError('Stock codec restoration could not be confirmed.')
  if self.experimental:
   if not getattr(self,'stock72',False) and self.original_frame_rate in (90,120):self.frame_rate(self.original_frame_rate)
   self.save_host_settings('HEVC',self.status['target_mbps'],self.status['fps'])
   if restart:self.start_server('HEVC',self.status['target_mbps'],self.status['fps']);self.cef('start')
  self.experimental=False
 def finish(self):
  errors=[];rollback_ok=False;close_ok=False;stock72=getattr(self,'stock72',False)
  self.root_exit_code=None
  try:
   if self.authenticated:
    try:
     self.recover(self.restart_on_close);rollback_ok=True
     self.update(active_codec='HEVC',stream_pid=self.pid)
    except Exception as error:errors.append('Recovery: '+diagnostic_error(error))
   if self.root:
    try:
     if self.root.poll() is None:
      if self.authenticated:
       if stock72:
        response=self.action('close',timeout=30)
        if response.get('closed') is not True or response.get('stock_client_verified') is not True or response.get('sha256')!='8ccabd2192c6988cd939be8e9adaefd7fa96b240cfe4fa7e0809fda6ec4cc92f':
         raise RuntimeError('Frame did not acknowledge exact stock client restoration.')
        close_ok=True
       else:
        self.root.stdin.write('{"action":"close"}\n');self.root.stdin.flush()
     elif self.authenticated:errors.append('Frame administrator session ended before close acknowledgement.')
    except Exception as error:errors.append('Frame close: '+diagnostic_error(error))
    finally:
     try:self.root.stdin.close()
     except Exception as error:errors.append('Close administrator input: '+diagnostic_error(error))
     try:self.root.wait(timeout=25)
     except Exception as error:errors.append('Wait for administrator exit: '+diagnostic_error(error))
     self.root_exit_code=self.root.returncode
     if self.authenticated and self.root_exit_code!=0:
      thread=getattr(self,'root_stderr_thread',None)
      if thread:thread.join(timeout=.25)
      context=self.root_error_context() if hasattr(self,'root_stderr_lock') else ''
      errors.append('Frame administrator exit code: '+str(self.root_exit_code)+context)
  finally:
   self.stop_heartbeat.set()
   if self.watch:
    try:self.watch.close()
    except Exception as error:errors.append('Close server watch: '+diagnostic_error(error))
    self.watch=None
   self.recovery_errors=errors
   self.restoration_confirmed=bool(stock72 and self.authenticated and rollback_ok and close_ok and self.root_exit_code==0 and not errors)
 def run(self,credentials):
  self.update();threading.Thread(target=self.heartbeat,daemon=True).start()
  try:
   password=credentials.pop()
   self.authenticate(password);password=None
   self.phase='host settings';self.load_host_state()
   self.switch(self.config['initial_codec'],self.config['target_mbps'],self.config['fps'])
   soft=time.monotonic()+SOFT_LIMIT;hard=self.root_started+ROOT_LIFETIME-RESTORE_MARGIN;expiring=False
   next_sample=0
   while time.monotonic()<hard:
    if self.root.poll() is not None:raise RuntimeError('Frame administrator session ended.')
    for path in sorted(self.requests.glob('request-*.json')):
     try:
      if path.is_symlink() or path.stat().st_size>4096:raise ValueError('Invalid request file')
      value=json.loads(path.read_text(encoding='utf-8-sig'));identifier,action=validate_request(value)
      if path.name!='request-'+identifier+'.json':raise ValueError('Request filename does not match its ID')
     except Exception:
      path.unlink(missing_ok=True);continue
     path.unlink()
     if action=='close':
      # A close request can race the exit watch. Never relaunch a stopped SteamVR.
      self.restart_on_close=bool(self.server_pid())
      self.update(state='switching',active_codec='Unknown',operation_id=identifier,last_result=None,message='Restoring stock HEVC and closing the temporary session.')
      self.stopping=True;break
     try:self.switch(value['codec'],value['target_mbps'],value['fps'],identifier)
     except Exception as error:
      original=diagnostic_error(error)
      try:self.recover()
      except Exception as recovery_error:
       raise RuntimeError(original+'; recovery: '+diagnostic_error(recovery_error)) from None
      self.update(state='error',active_codec='HEVC',stream_pid=self.pid,operation_id=identifier,
       message='Codec switch failed: '+original+'. Stock HEVC was restored.',last_result={'ok':False,'error':original})
    if self.stopping:break
    if self.pid and not self.server_alive():
     # SteamVR exited. Restore without relaunching it unless it was already started again.
     self.restart_on_close=bool(self.server_pid());break
    if self.status.get('state')=='ready' and self.status.get('active_codec')=='AV1' and time.monotonic()>=next_sample:
     try:self.sample_output()
     except (OSError,ValueError,KeyError,RuntimeError,subprocess.TimeoutExpired):pass
     next_sample=time.monotonic()+.9
    if time.monotonic()>=soft:
     if not self.experimental:break
     if not expiring:
      # Never stop a running game at the soft limit; restore when SteamVR next exits.
      expiring=True;self.update(message='The 90-minute codec session limit was reached. Stock HEVC is restored when SteamVR exits, or automatically within '+str(max(1,round((hard-time.monotonic())/60)))+' minutes.')
    time.sleep(.5)
  finally:
   password=None
   primary=sys.exc_info()[1]
   self.finish()
   if self.recovery_errors and (primary is None or isinstance(primary,KeyboardInterrupt)):
    self.phase='recovery'
    raise RuntimeError('Codec session closed without confirmed restoration.')
   if primary is None or isinstance(primary,KeyboardInterrupt):
    self.update(state='closed',message='Temporary codec session closed; HEVC restored.' if self.restart_on_close or not self.authenticated
     else 'Temporary codec session closed after SteamVR exited; HEVC settings restored.',last_result={'ok':True},restoration_confirmed=self.restoration_confirmed)

def failure_status(phase,reason,restored=False,recovery_errors=None,root_exit_code=None,unchanged=False):
 message='Codec service could not complete at '+phase+'. '+reason
 if restored:
  message+=' Stock VRLink and saved HEVC settings were restored; presentation is not verified.'
 if recovery_errors:message+=' Recovery: '+'; '.join(recovery_errors)[:1600]
 checkable=bool(unchanged and phase=='Frame administrator handshake' and not restored and not recovery_errors and root_exit_code in (1,255))
 return {'state':'closed' if restored else 'error','active_codec':'HEVC' if restored else 'Unknown','startup_unchanged':checkable,
         'message':message,'last_result':{'ok':False,'error':reason},'restoration_confirmed':bool(restored),
         'failure_phase':phase,'recovery_errors':recovery_errors or [],'root_exit_code':root_exit_code}

def main():
 parser=argparse.ArgumentParser();parser.add_argument('--service',action='store_true');parser.add_argument('--session-dir',type=pathlib.Path,required=True);parser.add_argument('--config',type=pathlib.Path,required=True);a=parser.parse_args()
 config=json.loads(a.config.read_text(encoding='utf-8-sig'))
 if a.config.stat().st_size>8192 or 'password' in config:raise ValueError('Invalid public codec configuration')
 supervisor=Supervisor(a.session_dir,config)
 # Hold one OS file lock for the entire owner lifetime. Never replace its file.
 import msvcrt
 lock=open(supervisor.directory/'owner.lock','a+b');lock.seek(0);lock.write(b'0');lock.flush();lock.seek(0)
 msvcrt.locking(lock.fileno(),msvcrt.LK_NBLCK,1)
 try:
  if sys.stdin.isatty():
   import getpass
   password=getpass.getpass('Frame administrator password (hidden): ')
  else:
   value=json.loads(sys.stdin.readline(2048));password=value.pop('password',None);value.clear()
  if not isinstance(password,str) or not password or len(password)>256 or '\n' in password or '\r' in password:raise ValueError('Administrator authentication is required')
  credentials=[password];password=None;supervisor.run(credentials)
 except KeyboardInterrupt:
  pass
 except Exception as error:
  supervisor.stop_heartbeat.set()
  reason=diagnostic_error(error)
  untouched=supervisor.stock72 and not supervisor.authenticated and supervisor.host_state is None and not supervisor.experimental and supervisor.pid==0
  supervisor.update(**failure_status(supervisor.phase,reason,supervisor.restoration_confirmed,supervisor.recovery_errors,supervisor.root_exit_code,untouched))
  raise SystemExit(1)
 finally:
  password=None;lock.seek(0);msvcrt.locking(lock.fileno(),msvcrt.LK_UNLCK,1);lock.close()
if __name__=='__main__':main()






