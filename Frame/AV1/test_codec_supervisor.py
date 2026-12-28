"""Pure contract tests; never controls a real Frame or SteamVR process."""
import io,json,os,pathlib,queue,sys,tempfile,threading,unittest,uuid
from unittest.mock import MagicMock,Mock,patch
import codec_supervisor as service
class CodecProtocolTests(unittest.TestCase):
 def test_stock_uses_the_paired_address_and_legacy_keeps_the_dongle(self):
  for host in ('frame','frame.local','10.35.78.1','192.168.1.52'):
   self.assertEqual(service.paired_target(host,True),'steamos@'+host)
  self.assertEqual(service.paired_target('10.35.78.1',False),'steamos@10.35.78.1')
  with self.assertRaises(ValueError):service.paired_target('frame',False)
  for host in (None,'','-V','bad@frame','frame:22','frame\n','host..test','a'*254,'host name'):
   with self.assertRaises(ValueError):service.paired_target(host,True)
 def test_ssh_options_use_the_pinned_setup_files(self):
  options=service.paired_options({'ssh_key':'test-key','ssh_known_hosts':r'C:\Users\A B\hosts'})
  self.assertIn('UserKnownHostsFile="C:/Users/A B/hosts"',options)
  for value in ('GlobalKnownHostsFile=NUL','StrictHostKeyChecking=yes','BatchMode=yes','IdentitiesOnly=yes'):
   self.assertIn(value,options)
  with self.assertRaises(ValueError):service.paired_options({'ssh_key':'key','ssh_known_hosts':'a"\n'})
 def test_handshake_marker_is_not_a_restoration_claim(self):
  for phase,code,errors,unchanged,eligible in (
    ('Frame administrator handshake',255,[],True,True),('Frame administrator handshake',1,[],True,True),
    ('Frame administrator handshake',255,['wait failed'],True,False),('Frame administrator handshake',None,[],True,False),
    ('Frame administrator handshake',255,[],False,False),('Frame codec activation',255,[],True,False)):
   status=service.failure_status(phase,'SSH interrupted',False,errors,code,unchanged)
   self.assertIs(status['startup_unchanged'],eligible)
   self.assertFalse(status['restoration_confirmed'])
   self.assertEqual(status['state'],'error')
 def test_ssh_connection_diagnostics_distinguish_failures_without_logging_remote_text(self):
  for line,category in [('Connection timed out','SSH connection timed out'),('Connection refused','SSH connection refused'),
                        ('No route to host','SSH route unavailable'),('Could not resolve hostname','SSH address did not resolve')]:
   self.assertEqual(service.root_stderr_category('ssh: private-host '+line),category)
 def test_live_sample_uses_completed_output_and_checks_pid(self):
  instance=object.__new__(service.Supervisor);instance.pid=11
  state=dict(pid=11,locks=67,encodes=72,bytes=2219,bitstream_bit_depth=10,errors=0,unrelated='ignored')
  with patch.object(instance,'stats',return_value=state),patch.object(instance,'update') as update:
   instance.sample_output()
   sample=update.call_args.kwargs['output_sample']
   self.assertEqual(sample['locks'],67)
   self.assertEqual(sample['bytes'],2219)
   self.assertNotIn('unrelated',sample)
   state['pid']=12;instance.sample_output()
   self.assertEqual(update.call_count,1)
 def test_av1_releases_the_resident_driver_before_hevc_start(self):
  instance=object.__new__(service.Supervisor);instance.av1_reservation=None
  kernel=MagicMock();kernel.CreateEventW.return_value=123
  with patch.object(service.c,'WinDLL',return_value=kernel):
   instance.reserve_av1(True);instance.reserve_av1(True)
   kernel.CreateEventW.assert_called_once()
   self.assertEqual(instance.av1_reservation,123)
   instance.reserve_av1(False);instance.reserve_av1(False)
   kernel.CloseHandle.assert_called_once_with(123)
   self.assertIsNone(instance.av1_reservation)
 def test_supported_modes_and_rates(self):
  for codec in service.MODES:
   for fps in (90,120):service.validate_mode(codec,100,fps)
 def test_h264_high_budget_preserves_av1_bounds(self):
  for fps in (90,120):service.validate_mode('H.264',500,fps)
  for values in (('H.264',501,90),('H.264',500.0,90),('AV1',481,90),('HEVC',501,90)):
   with self.assertRaises(ValueError):service.validate_mode(*values)
 def test_unknown_mode_rate_and_unbounded_bitrate_rejected(self):
  for values in (('VP9',100,90),('AV1',481,90),('AV1',24,90),('AV1',100,91),('AV1',True,90)):
   with self.assertRaises(ValueError):service.validate_mode(*values)
 def test_request_id_and_version(self):
  request={'protocol_version':1,'id':str(uuid.uuid4()),'action':'switch','codec':'H.264','target_mbps':100,'fps':90}
  self.assertEqual(service.validate_request(request),(request['id'],'switch'))
  for field,value in (('id','../escape'),('protocol_version',2),('action','exec')):
   changed=dict(request);changed[field]=value
   with self.assertRaises((ValueError,KeyError)):service.validate_request(changed)
 def root_reader(self,lines,categories=()):
  instance=object.__new__(service.Supervisor)
  instance.root_replies=queue.Queue()
  for line in lines:instance.root_replies.put(line)
  instance.root_startup_noise=0
  instance.root_stderr_categories=set(categories);instance.root_stderr_lock=threading.Lock();instance.root_stderr_thread=None
  return instance
 def test_root_stdin_uses_lf_on_windows(self):
  raw=io.BytesIO()
  with io.TextIOWrapper(raw,encoding='utf-8',newline='\r\n') as pipe:
   service.configure_root_input(pipe)
   pipe.write('example\n');pipe.flush()
   self.assertEqual(raw.getvalue(),b'example\n')
 def test_root_action_reports_remote_error_with_action(self):
  instance=self.root_reader(['{"ok":false,"error":"Invalid nonblank JSON request"}\n'])
  instance.root=Mock()
  with self.assertRaisesRegex(RuntimeError,'Frame inventory rejected: Invalid nonblank JSON request'):
   instance.action('inventory')
 def test_root_greeting_ignores_blank_and_banner(self):
  instance=self.root_reader(['\n','Welcome to SteamOS\n','  \r\n','{"root_ready":true,"stock_driver_path":true}\n'])
  self.assertEqual(instance.root_receive(1,greeting=True),{'root_ready':True,'stock_driver_path':True})
  self.assertEqual(instance.root_startup_noise,3)
 def test_root_action_remains_strict_after_handshake(self):
  instance=self.root_reader(['\n','not a reply\n','{"ok":true}\n'])
  with self.assertRaisesRegex(RuntimeError,'non-JSON'):instance.root_receive(1)
  self.assertEqual(instance.root_replies.qsize(),1)
 def test_malformed_json_greeting_is_not_a_banner(self):
  instance=self.root_reader(['{"root_ready":\n'])
  with self.assertRaisesRegex(RuntimeError,'non-JSON'):instance.root_receive(1,greeting=True)
 def test_root_greeting_banner_limit(self):
  instance=self.root_reader(['hello\n']*33+['{"root_ready":true}\n'])
  with self.assertRaisesRegex(RuntimeError,'Excessive SSH startup output'):instance.root_receive(1,greeting=True)
 def test_root_eof_reports_safe_stderr_classification(self):
  instance=self.root_reader(['\n',None],['sudo authentication rejected'])
  with self.assertRaisesRegex(RuntimeError,'sudo authentication rejected'):
   instance.root_receive(1,greeting=True)
 def test_root_timeout_has_specific_error(self):
  with self.assertRaisesRegex(RuntimeError,'response timed out'):self.root_reader([]).root_receive(.01,greeting=True)
 def test_non_object_root_reply_is_rejected(self):
  with self.assertRaisesRegex(RuntimeError,'response shape'):self.root_reader(['[]\n']).root_receive(1)
 def test_stderr_diagnostics_never_include_raw_text(self):
  self.assertEqual(service.root_stderr_category('Sorry, try again.'),'sudo authentication rejected')
  self.assertEqual(service.root_stderr_category('Permission denied (publickey).'),'SSH key authentication rejected')
  self.assertEqual(service.root_stderr_category('unrecognized private string'),'other SSH/sudo stderr output (not recorded)')
 def test_failed_codec_switch_attempts_stock_recovery(self):
  instance=object.__new__(service.Supervisor)
  instance.pid=0;instance.watch=None;instance.authenticated=False;instance.root=None;instance.config={'initial_codec':'AV1','target_mbps':100,'fps':90}
  instance.stop_heartbeat=threading.Event();instance.restart_on_close=True
  with patch.object(instance,'update'),patch.object(instance,'heartbeat'),patch.object(instance,'authenticate',side_effect=RuntimeError('authentication rejected')):
   with self.assertRaises(RuntimeError):instance.run(['secret-for-test'])
  self.assertTrue(instance.stop_heartbeat.is_set())
 def test_server_lookup_matches_only_this_steamvr_install(self):
  instance=object.__new__(service.Supervisor);instance.vr=pathlib.Path(r'C:\Steam\steamapps\common\SteamVR\bin\win64')
  with patch.object(service,'process_paths',return_value=[]):self.assertEqual(instance.server_pid(),0)
  with patch.object(service,'process_paths',return_value=[(7,r'D:\Other\SteamVR\bin\win64\vrserver.exe'),(9,r'c:\steam\steamapps\common\steamvr\bin\win64\vrserver.exe')]):
   self.assertEqual(instance.server_pid(),9)
 def test_encoder_failure_is_preserved_before_recovery(self):
  instance=object.__new__(service.Supervisor)
  with tempfile.TemporaryDirectory() as directory:
   instance.directory=pathlib.Path(directory)
   instance.check_encoder_errors({'errors':0},'H.264',400,90)
   self.assertFalse((instance.directory/'encoder-failure.json').exists())
   state={'errors':1,'initialize_status':8,'width':1024,'height':4096,
    'source_fps_num':90,'source_fps_den':1,'initialize_error':'unsupported parameters'}
   with self.assertRaisesRegex(RuntimeError,'initialization status 8, source 1024x4096 at 90/1'):
    instance.check_encoder_errors(state,'H.264',400,90)
   saved=json.loads((instance.directory/'encoder-failure.json').read_text())
   self.assertEqual(saved['encoder'],state)
   self.assertEqual((saved['codec'],saved['target_mbps'],saved['fps']),('H.264',400,90))
 def test_atomic_status_retries_transient_windows_reader(self):
  with tempfile.TemporaryDirectory() as directory:
   path=pathlib.Path(directory)/'status.json';path.write_text('{"old":true}')
   replace=service.os.replace
   attempts=0
   def transient_reader(source,target):
    nonlocal attempts
    attempts+=1
    if attempts==1:raise PermissionError()
    return replace(source,target)
   with patch.object(service.os,'replace',side_effect=transient_reader) as call,patch.object(service.time,'sleep'):
    service.atomic_json(path,{'ready':True})
    self.assertEqual(call.call_count,2)
   self.assertEqual(json.loads(path.read_text()),{'ready':True})
   self.assertEqual(list(path.parent.glob('*.tmp')),[])
 def test_atomic_status_failure_preserves_previous_and_cleans_temp(self):
  with tempfile.TemporaryDirectory() as directory:
   path=pathlib.Path(directory)/'status.json';path.write_text('{"old":true}')
   with patch.object(service.os,'replace',side_effect=PermissionError()),patch.object(service.time,'sleep'):
    with self.assertRaises(PermissionError):service.atomic_json(path,{'ready':True})
   self.assertEqual(json.loads(path.read_text()),{'old':True})
   self.assertEqual(list(path.parent.glob('*.tmp')),[])
 def test_heartbeat_survives_failed_status_write(self):
  instance=object.__new__(service.Supervisor)
  instance.stop_heartbeat=Mock();instance.stop_heartbeat.wait.side_effect=[False,False,True]
  with patch.object(instance,'update',side_effect=[PermissionError(),None]) as update:
   instance.heartbeat()
   self.assertEqual(update.call_count,2)
 def test_process_inventory_and_exit_watch_use_windows_handles(self):
  # Real Windows calls against this test process; no shell is started.
  self.assertIn(os.getpid(),[pid for pid,_ in service.process_paths(pathlib.Path(sys.executable).name)])
  watch=service.ProcessWatch(os.getpid())
  try:self.assertTrue(watch.alive())
  finally:watch.close()
  self.assertFalse(watch.alive())

class HostSettingsTests(unittest.TestCase):
 def setUp(self):
  self.temporary=tempfile.TemporaryDirectory();root=pathlib.Path(self.temporary.name)
  (root/'config').mkdir();self.settings=root/'config/steamvr.vrsettings'
  self.user={'targetBandwidth':150.0,'automaticBandwidth':True,'allowMultipleLinks':True,'streamFormatWidth':1280,'enableNAT':True}
  self.settings.write_text(json.dumps({'driver_vrlink':dict(self.user),'steamvr':{'preferredRefreshRate':90}}),encoding='utf-8')
  self.instance=object.__new__(service.Supervisor);self.instance.steam=root
  self.instance.directory=root/'session';self.instance.directory.mkdir();self.instance.host_path=self.instance.directory/'host-original.json'
 def tearDown(self):self.temporary.cleanup()
 def driver(self):return json.loads(self.settings.read_text(encoding='utf-8'))['driver_vrlink']
 def test_codec_session_writes_codec_values_then_hevc_restores_user_settings(self):
  self.instance.load_host_state()
  with patch.object(self.instance,'server_pid',return_value=0):
   self.instance.save_host_settings('H.264',300,120)
   self.assertEqual(self.driver()['streamFormatWidth'],1024);self.assertFalse(self.driver()['automaticBandwidth'])
   self.assertEqual(self.driver()['targetBandwidth'],300.0)
   self.instance.save_host_settings('HEVC',300,120)
  # Keys absent before the session are removed again; unrelated keys are untouched.
  self.assertEqual(self.driver(),self.user)
  restored=json.loads(self.settings.read_text(encoding='utf-8'))['steamvr']
  self.assertEqual(restored['preferredRefreshRate'],90)
 def test_av1_keeps_the_users_width_within_its_packed_bound(self):
  self.assertEqual(service.codec_host_values('AV1',100,{'streamFormatWidth':1280})['streamFormatWidth'],1280)
  self.assertEqual(service.codec_host_values('AV1',100,{'streamFormatWidth':2048})['streamFormatWidth'],1536)
  self.assertEqual(service.codec_host_values('AV1',100,{})['streamFormatWidth'],1536)
 def test_stock72_uses_conservative_width(self):
  self.assertEqual(service.codec_host_values('AV1',100,{'streamFormatWidth':1536},stock72=True)['streamFormatWidth'],1024)
 def test_stock72_200_mbps_host_settings_and_restore(self):
  self.instance.stock72=True;self.instance.load_host_state()
  with patch.object(self.instance,'server_pid',return_value=0):
   self.instance.save_host_settings('AV1',200,90)
   self.assertEqual(self.driver()['targetBandwidth'],200.0)
   self.assertEqual(self.driver()['recommendedBandwidthMbit'],200)
   self.assertEqual(self.driver()['streamFormatWidth'],1024)
   self.assertTrue(self.driver()['allowMultipleLinks'])
   self.instance.save_host_settings('HEVC',200,90)
  self.assertEqual(self.driver(),self.user)
 def test_auto_leaves_target_and_recommendation_alone_and_preserves_live_changes(self):
  x=self.instance;x.stock72=True;x.load_host_state()
  x.stream_options=service.stream_options(dict(target_mbps=480,manual_mbps=323,automatic_bandwidth=True))
  with patch.object(x,'server_pid',return_value=0):
   x.save_host_settings('AV1',480,90)
   self.assertEqual(self.driver()['targetBandwidth'],150)
   self.assertNotIn('recommendedBandwidthMbit',self.driver())
   self.assertNotIn('allowMultipleLinks',x.host_state['applied'])
   data=x.read_settings();data['driver_vrlink'].update(targetBandwidth=742,automaticBandwidth=False)
   self.settings.write_text(json.dumps(data))
   x.save_host_settings('HEVC',480,90)
   self.assertEqual(self.driver(),dict(self.user,targetBandwidth=742,automaticBandwidth=False))
 def test_manual_500_and_explicit_links_restore_missing_keys(self):
  x=self.instance;x.stock72=True
  self.user.pop('allowMultipleLinks')
  self.settings.write_text(json.dumps({'driver_vrlink':self.user}))
  x.load_host_state()
  x.stream_options=service.stream_options(dict(target_mbps=480,manual_mbps=500,allow_multiple_links=True))
  with patch.object(x,'server_pid',return_value=0):
   x.save_host_settings('AV1',480,90)
   self.assertTrue(self.driver()['allowMultipleLinks'])
   self.assertEqual(self.driver()['targetBandwidth'],500)
   self.assertFalse(self.driver()['automaticBandwidth'])
   x.save_host_settings('HEVC',480,90)
   self.assertEqual(self.driver(),self.user)
 def test_live_manual_does_not_become_a_permanent_av1_ceiling(self):
  for initial in (25,100,323,480,500):
   options=service.stream_options(dict(live_bandwidth=True,target_mbps=480,manual_mbps=initial))
   values=service.codec_host_values('AV1',480,{},True,*options)
   self.assertEqual(values['targetBandwidth'],initial)
   self.assertEqual(values['recommendedBandwidthMbit'],initial)
   self.assertFalse(values['automaticBandwidth'])
   self.assertNotIn('allowMultipleLinks',values)
  for bad in [dict(target_mbps=100,live_bandwidth=True),dict(target_mbps=480,live_bandwidth=1)]:
   with self.assertRaises(ValueError):service.stream_options(dict(manual_mbps=100,**bad))
 def test_live_auto_keeps_numeric_settings_out_of_the_session(self):
  options=service.stream_options(dict(live_bandwidth=True,automatic_bandwidth=True,target_mbps=480,manual_mbps=25))
  values=service.codec_host_values('AV1',480,{},True,*options)
  self.assertTrue(values['automaticBandwidth'])
  self.assertNotIn('targetBandwidth',values)
  self.assertNotIn('recommendedBandwidthMbit',values)
 def test_invalid_profiles_refused(self):
  for bad in [dict(preset=8),dict(vbv_frames=True),dict(multipass=3),dict(cbr=-1)]:
   with self.assertRaises(ValueError):service.encoder_options(bad)
  for bad in [dict(automatic_bandwidth=1),dict(allow_multiple_links=1),dict(manual_mbps=501),dict(manual_mbps=222)]:
   with self.assertRaises(ValueError):service.stream_options(dict(target_mbps=480,**bad))
 def test_interrupted_session_restores_the_originals_it_saved(self):
  self.instance.load_host_state()
  with patch.object(self.instance,'server_pid',return_value=0):self.instance.save_host_settings('H.264',400,120)
  # A new owner after a crash must not treat the leftover H.264 values or refresh rate as the user's settings.
  restarted=object.__new__(service.Supervisor);restarted.steam=self.instance.steam;restarted.directory=self.instance.directory
  restarted.host_path=self.instance.host_path;restarted.load_host_state()
  self.assertEqual(restarted.host_state['original'],service.host_values(self.user))
  self.assertEqual(restarted.original_preferred_refresh,90)
  self.assertTrue(restarted.original_preferred_refresh_present)
 def test_user_edits_after_an_interrupted_session_are_kept(self):
  self.instance.load_host_state()
  with patch.object(self.instance,'server_pid',return_value=0):self.instance.save_host_settings('H.264',400,90)
  data=json.loads(self.settings.read_text(encoding='utf-8'));data['driver_vrlink']['targetBandwidth']=200.0
  self.settings.write_text(json.dumps(data),encoding='utf-8')
  restarted=object.__new__(service.Supervisor);restarted.steam=self.instance.steam;restarted.directory=self.instance.directory
  restarted.host_path=self.instance.host_path;restarted.load_host_state()
  self.assertEqual(restarted.host_state['original']['targetBandwidth'],200.0)

class SessionLifecycleTests(unittest.TestCase):
 def make(self):
  instance=object.__new__(service.Supervisor)
  instance.status={'target_mbps':300,'fps':90};instance.pid=0;instance.watch=None;instance.original_frame_rate=None
  return instance
 def test_wait_decoder_available_polls_until_released(self):
  instance=self.make()
  busy={'open_decoder_users':[{'pid':73,'comm':'vrlink'}],'blocking_decoder_users':[{'pid':73,'comm':'vrlink'}]}
  idle={'open_decoder_users':[],'blocking_decoder_users':[]}
  with patch.object(instance,'action',side_effect=[busy,idle]) as action,patch.object(instance,'update') as update,patch.object(service.time,'sleep'):
   self.assertEqual(instance.wait_decoder_available(),idle)
  self.assertEqual(action.call_count,2);update.assert_called_once()
 def test_wait_decoder_available_accepts_verified_background_context(self):
  instance=self.make()
  ui={'open_decoder_users':[{'pid':3069,'decoder_user':'steamwebhelper'}],'blocking_decoder_users':[]}
  with patch.object(instance,'action') as action,patch.object(instance,'update') as update:
   self.assertEqual(instance.wait_decoder_available(ui),ui)
  action.assert_not_called();update.assert_not_called()
 def test_wait_decoder_available_timeout_records_blockers(self):
  instance=self.make()
  busy={'open_decoder_users':[{'pid':73,'comm':'vrlink'}],'blocking_decoder_users':[{'pid':73,'comm':'vrlink'}]}
  with tempfile.TemporaryDirectory() as directory:
   instance.directory=pathlib.Path(directory)
   with patch.object(instance,'update'),patch.object(instance,'action') as action:
    with self.assertRaisesRegex(RuntimeError,'vrlink'):
     instance.wait_decoder_available(busy,seconds=0,stop_error='Stop rejected')
   action.assert_not_called()
   recorded=json.loads((instance.directory/'decoder-blockers.json').read_text())
   self.assertEqual(recorded['open_decoder_users'],busy['open_decoder_users'])
   self.assertEqual(recorded['cef_stop_error'],'Stop rejected')
 def test_wait_decoder_available_refuses_missing_inventory(self):
  with self.assertRaisesRegex(RuntimeError,'inventory unavailable'):
   self.make().wait_decoder_available({})
 def test_busy_decoder_blocks_before_host_settings_and_mount(self):
  instance=self.make();instance.stock72=True
  receiver={'current_driver':'qcom-iris','client_trial_active':False,'open_decoder_users':[{'pid':73}],'blocking_decoder_users':[{'pid':73}]}
  with patch.object(instance,'update'),patch.object(instance,'cef',side_effect=RuntimeError('Stop rejected')),       patch.object(instance,'stop_server'),patch.object(instance,'action',return_value={'inventory':receiver}) as action,       patch.object(instance,'wait_decoder_available',side_effect=RuntimeError('busy')) as wait,       patch.object(instance,'frame_rate') as rate,patch.object(instance,'save_host_settings') as save:
   with self.assertRaisesRegex(RuntimeError,'busy'):instance.switch('AV1',100,90)
  wait.assert_called_once_with(receiver,stop_error='Stop rejected')
  action.assert_called_once_with('rollback');rate.assert_not_called();save.assert_not_called()
 def test_failure_status_only_reports_verified_restoration(self):
  unresolved=service.failure_status('activation','busy')
  self.assertEqual((unresolved['state'],unresolved['active_codec']),('error','Unknown'))
  restored=service.failure_status('activation','busy',True)
  self.assertEqual((restored['state'],restored['active_codec']),('closed','HEVC'))
  self.assertFalse(restored['last_result']['ok'])
  self.assertIn('presentation is not verified',restored['message'])
 def test_close_while_steamvr_exits_does_not_restart_it(self):
  for pid in (0,1234):
   with self.subTest(pid=pid),tempfile.TemporaryDirectory() as folder:
    instance=self.make();instance.stock72=True;instance.authenticated=True
    instance.root=Mock(returncode=0);instance.root.poll.return_value=None
    instance.config={'initial_codec':'AV1','target_mbps':100,'fps':90}
    instance.root_started=service.time.monotonic();instance.stop_heartbeat=threading.Event()
    instance.requests=pathlib.Path(folder);identifier=str(uuid.uuid4())
    request=instance.requests/('request-'+identifier+'.json')
    request.write_text(json.dumps({'protocol_version':1,'id':identifier,'action':'close'}))
    reply={'closed':True,'stock_client_verified':True,'sha256':'8ccabd2192c6988cd939be8e9adaefd7fa96b240cfe4fa7e0809fda6ec4cc92f'}
    with patch.object(instance,'heartbeat'),patch.object(instance,'update'),patch.object(instance,'authenticate'),patch.object(instance,'load_host_state'),patch.object(instance,'switch'),patch.object(instance,'server_pid',return_value=pid),patch.object(instance,'recover') as recover,patch.object(instance,'action',return_value=reply):
     instance.run(['test'])
    recover.assert_called_once_with(bool(pid))
    self.assertFalse(request.exists())
    self.assertTrue(instance.restoration_confirmed)
 def test_failed_initial_switch_confirms_clean_stock_restoration(self):
  instance=self.make();instance.stock72=True;instance.authenticated=True
  instance.root=Mock(returncode=0);instance.root.poll.return_value=None
  instance.config={'initial_codec':'AV1','target_mbps':100,'fps':90}
  instance.restart_on_close=True;instance.stop_heartbeat=threading.Event()
  with patch.object(instance,'update'),patch.object(instance,'heartbeat'),patch.object(instance,'authenticate'),       patch.object(instance,'load_host_state'),patch.object(instance,'switch',side_effect=RuntimeError('busy')),       patch.object(instance,'recover') as recover,patch.object(instance,'action',return_value={'closed':True,'stock_client_verified':True,'sha256':'8ccabd2192c6988cd939be8e9adaefd7fa96b240cfe4fa7e0809fda6ec4cc92f'}):
   with self.assertRaisesRegex(RuntimeError,'busy'):instance.run(['test'])
  recover.assert_called_once_with(True)
  self.assertTrue(instance.restoration_confirmed)
 def test_initial_failure_not_replaced_by_rollback_and_close_failures(self):
  instance=self.make();instance.stock72=True;instance.authenticated=True
  instance.root=Mock(returncode=1);instance.root.poll.return_value=None
  instance.config={'initial_codec':'AV1','target_mbps':100,'fps':90}
  instance.restart_on_close=True;instance.stop_heartbeat=threading.Event()
  with patch.object(instance,'update'),patch.object(instance,'heartbeat'),patch.object(instance,'authenticate'),       patch.object(instance,'load_host_state'),patch.object(instance,'switch',side_effect=RuntimeError('encoder response failed')),       patch.object(instance,'recover',side_effect=RuntimeError('rollback rejected')),       patch.object(instance,'action',side_effect=RuntimeError('close rejected')):
   with self.assertRaisesRegex(RuntimeError,'encoder response failed'):instance.run(['test'])
  self.assertFalse(instance.restoration_confirmed);self.assertTrue(instance.stop_heartbeat.is_set())
  self.assertEqual(instance.root_exit_code,1)
  self.assertEqual(len(instance.recovery_errors),3)
  self.assertIn('rollback rejected',instance.recovery_errors[0])
  self.assertIn('close rejected',instance.recovery_errors[1])
  status=service.failure_status(instance.phase,'encoder response failed',False,instance.recovery_errors,instance.root_exit_code)
  self.assertEqual(status['last_result']['error'],'encoder response failed')
  self.assertIn('rollback rejected',status['message'])
 def test_stock72_host_settings_restored_even_if_frame_rejects_rollback(self):
  instance=self.make();instance.stock72=True;instance.experimental=True
  with patch.object(instance,'stop_server'),patch.object(instance,'cef'),       patch.object(instance,'action',side_effect=RuntimeError('remote rollback rejected')),       patch.object(instance,'save_host_settings') as save,patch.object(instance,'start_server') as start:
   with self.assertRaisesRegex(RuntimeError,'remote rollback rejected'):instance.recover()
  save.assert_called_once_with('HEVC',300,90);start.assert_not_called()
 def test_stock72_close_ack_without_exact_client_hash_is_not_confirmation(self):
  instance=self.make();instance.stock72=True;instance.authenticated=True
  instance.root=Mock(returncode=0);instance.root.poll.return_value=None
  instance.restart_on_close=True;instance.stop_heartbeat=threading.Event()
  with patch.object(instance,'recover'),patch.object(instance,'update'),       patch.object(instance,'action',return_value={'closed':True,'stock_client_verified':True,'sha256':'wrong'}):
   instance.finish()
  self.assertFalse(instance.restoration_confirmed)
  self.assertIn('exact stock client',instance.recovery_errors[0])
 def test_verification_snapshot_survives_inventory_failure(self):
  instance=self.make();instance.stock72=True;instance.pid=73
  stock={'current_driver':'qcom-iris','client_trial_active':False,'open_decoder_users':[],'blocking_decoder_users':[]}
  with tempfile.TemporaryDirectory() as directory:
   instance.directory=pathlib.Path(directory)
   with patch.object(instance,'update'),patch.object(instance,'cef'),patch.object(instance,'stop_server'),        patch.object(instance,'action',side_effect=[{'inventory':stock},{'bound':True},{'mounted':True},RuntimeError('inventory failed')]),        patch.object(instance,'save_host_settings'),patch.object(instance,'start_server'):
    with self.assertRaisesRegex(RuntimeError,'inventory failed'):instance.switch('AV1',100,90)
   recorded=json.loads((instance.directory/'stream-verification.json').read_text())
   self.assertEqual(recorded['step'],'inventory');self.assertEqual(recorded['error'],'inventory failed')
   self.assertFalse(recorded['ready'])
 def test_stock72_verifies_90fps_without_forcing_panel_rate(self):
  for observation in (120,RuntimeError('display query unavailable')):
   with self.subTest(observation=observation):
    instance=self.make();instance.stock72=True;instance.pid=73
    stock={'current_driver':'qcom-iris','client_trial_active':False,'open_decoder_users':[],'blocking_decoder_users':[]}
    trial={'current_driver':'qcom-iris','client_trial_active':True,'client_codec':'AV1','open_decoder_users':[{'patched_client':True}]}
    encoder={'errors':0,'initializes':1,'locks':1,'source_fps_num':90,'source_fps_den':1}
    probe=Mock(side_effect=observation) if isinstance(observation,Exception) else Mock(return_value=observation)
    with patch.object(instance,'update') as update,patch.object(instance,'cef'),patch.object(instance,'stop_server'),         patch.object(instance,'action',side_effect=[{'inventory':stock},{'bound':True},{'mounted':True},trial]),         patch.object(instance,'frame_rate') as write_rate,patch.object(instance,'observe_frame_rate',probe),         patch.object(instance,'save_host_settings') as save,patch.object(instance,'start_server'),         patch.object(instance,'stats',side_effect=[encoder,{'codec':'AV1','gop_seconds':1,'gop_frames':90,'input_bit_depth':8,'output_bit_depth':8,'average_bps':100000000,'peak_bps':100000000},{'locks':2}]),patch.object(service.time,'sleep'):
     instance.switch('AV1',100,90)
    write_rate.assert_not_called();save.assert_called_once_with('AV1',100,90);probe.assert_called_once()
    ready=update.call_args.kwargs
    self.assertEqual((ready['state'],ready['active_codec'],ready['fps']),('ready','AV1',90))
    self.assertEqual(ready['observed_display_hz'],None if isinstance(observation,Exception) else observation)
 def test_stock72_recovery_does_not_modify_panel_preference(self):
  instance=self.make();instance.stock72=True;instance.experimental=True;instance.original_frame_rate=120
  inventory={'inventory':{'current_driver':'qcom-iris','client_trial_active':False,'client_sha256':'8ccabd2192c6988cd939be8e9adaefd7fa96b240cfe4fa7e0809fda6ec4cc92f'}}
  with patch.object(instance,'stop_server'),patch.object(instance,'cef'),patch.object(instance,'action',return_value=inventory),       patch.object(instance,'save_host_settings') as save,patch.object(instance,'frame_rate') as rate:
   instance.recover(restart=False)
  rate.assert_not_called();save.assert_called_once_with('HEVC',300,90)
 def test_frame_rate_observation_uses_read_only_template(self):
  instance=self.make();instance.package=pathlib.Path(service.__file__).parent
  with patch.object(instance,'frame',return_value='{"display_hz":120,"error":0}') as frame:
   self.assertEqual(instance.observe_frame_rate(),120)
  self.assertIn('fps=0',frame.call_args.args[0]);self.assertEqual(frame.call_args.args[1],6)
 def test_frame_rate_template_query_and_matching_rate_never_request_settings(self):
  import contextlib,ctypes
  template=(pathlib.Path(service.__file__).parent/'frame_rate_remote.py').read_text()
  for requested in (0,120):
   lib=Mock();system=[None]*24;system[23]=lambda device,prop,error:120.0
   def table(name,error):
    self.assertEqual(name,b'FnTable:IVRSystem_026')
    return system
   lib.VR_GetGenericInterface.side_effect=table
   output=io.StringIO()
   with patch.object(ctypes,'CDLL',return_value=lib),patch.object(ctypes,'cast',side_effect=lambda p,t:p),        patch.object(ctypes,'CFUNCTYPE',return_value=lambda function:function),contextlib.redirect_stdout(output):
    exec(compile(template.replace('__FPS__',str(requested)),'frame_rate_remote.py','exec'),{})
   self.assertEqual(json.loads(output.getvalue())['display_hz'],120.0)
   lib.VR_GetGenericInterface.assert_called_once();lib.VR_ShutdownInternal.assert_called_once()
 def test_gop_test_value_is_bounded_and_legacy_unchanged(self):
  for val in ('1','2','3'):self.assertEqual(service.av1_gop_seconds(val,True),int(val))
  for val in ('0','4','3.0','invalid',''):
   with self.assertRaises(ValueError):service.av1_gop_seconds(val,True)
  self.assertEqual(service.av1_gop_seconds('3',False),1)
 def test_stock72_server_forwards_gop_without_increasing_budget(self):
  instance=self.make();instance.stock72=True;instance.gop_seconds=3
  instance.steam=pathlib.Path(r'C:\Steam');instance.backend=pathlib.Path(r'C:\CodecLab\Backend')
  with patch.object(service.subprocess,'Popen'),patch.object(service.subprocess,'run',return_value=MagicMock(returncode=0)) as run,       patch.object(instance,'server_pid',return_value=42),patch.object(service,'ProcessWatch'):
   instance.start_server('AV1',100,90)
  self.assertEqual(run.call_args.args[0][3:10],['install','100000000','100000000','0','90','1','3'])
 def test_wrong_live_gop_identity_refuses_ready(self):
  instance=self.make();instance.stock72=True;instance.gop_seconds=3;instance.pid=73
  stock={'current_driver':'qcom-iris','client_trial_active':False,'open_decoder_users':[],'blocking_decoder_users':[]}
  trial={'current_driver':'qcom-iris','client_trial_active':True,'client_codec':'AV1','open_decoder_users':[{'patched_client':True}]}
  encoder={'errors':0,'initializes':1,'locks':1,'source_fps_num':90,'source_fps_den':1}
  with patch.object(instance,'update'),patch.object(instance,'cef'),patch.object(instance,'stop_server'),       patch.object(instance,'action',side_effect=[{'inventory':stock},{'bound':True},{'mounted':True},trial]),       patch.object(instance,'save_host_settings'),patch.object(instance,'start_server'),       patch.object(instance,'stats',side_effect=[encoder,{'codec':'AV1','gop_seconds':1,'gop_frames':90,'input_bit_depth':8,'output_bit_depth':8,'average_bps':100000000,'peak_bps':100000000}]):
   with self.assertRaisesRegex(RuntimeError,'GOP does not match'):
    instance.switch('AV1',100,90)
 def test_stock72_480_mbps_passes_host_and_live_identity(self):
  for target in (100,150,200,300,400,480):
   instance=self.make();instance.stock72=True;instance.gop_seconds=1;instance.pid=73
   stock={'current_driver':'qcom-iris','client_trial_active':False,'open_decoder_users':[],'blocking_decoder_users':[]}
   trial={'current_driver':'qcom-iris','client_trial_active':True,'client_codec':'AV1','open_decoder_users':[{'patched_client':True}]}
   encoder={'errors':0,'initializes':1,'locks':1,'source_fps_num':90,'source_fps_den':1}
   identity={'codec':'AV1','gop_seconds':1,'gop_frames':90,'input_bit_depth':8,'output_bit_depth':8,'average_bps':target*1000000,'peak_bps':target*1000000}
   with patch.object(instance,'update') as update,patch.object(instance,'cef'),patch.object(instance,'stop_server'),patch.object(instance,'action',side_effect=[{'inventory':stock},{'bound':True},{'mounted':True},trial]),patch.object(instance,'save_host_settings') as save,patch.object(instance,'start_server') as start,patch.object(instance,'observe_frame_rate',return_value=90),patch.object(instance,'stats',side_effect=[encoder,identity,{'locks':2}]),patch.object(service.time,'sleep'):
    instance.switch('AV1',target,90)
   save.assert_called_once_with('AV1',target,90);start.assert_called_once_with('AV1',target,90)
   self.assertEqual(update.call_args.kwargs['state'],'ready')
   self.assertEqual(update.call_args.kwargs['target_mbps'],target)
 def test_stock72_rejects_mismatched_encoder_ceiling(self):
  instance=self.make();instance.stock72=True;instance.gop_seconds=1;instance.pid=73
  stock={'current_driver':'qcom-iris','client_trial_active':False,'open_decoder_users':[],'blocking_decoder_users':[]}
  trial={'current_driver':'qcom-iris','client_trial_active':True,'client_codec':'AV1','open_decoder_users':[{'patched_client':True}]}
  encoder={'errors':0,'initializes':1,'locks':1,'source_fps_num':90,'source_fps_den':1}
  identity={'codec':'AV1','gop_seconds':1,'gop_frames':90,'input_bit_depth':8,'output_bit_depth':8,'average_bps':100000000,'peak_bps':100000000}
  with patch.object(instance,'update'),patch.object(instance,'cef'),patch.object(instance,'stop_server'),patch.object(instance,'action',side_effect=[{'inventory':stock},{'bound':True},{'mounted':True},trial]),patch.object(instance,'save_host_settings'),patch.object(instance,'start_server'),patch.object(instance,'stats',side_effect=[encoder,identity]):
   with self.assertRaisesRegex(RuntimeError,'bitrate ceiling does not match'):instance.switch('AV1',200,90)
 def test_stock72_start_server_passes_200_mbps_unfixed(self):
  instance=self.make();instance.stock72=True;instance.gop_seconds=1
  instance.steam=pathlib.Path('Steam');instance.backend=pathlib.Path('CodecLab/Backend')
  with patch.object(service.subprocess,'Popen'),patch.object(service.subprocess,'run',return_value=MagicMock(returncode=0)) as run,patch.object(instance,'server_pid',return_value=42),patch.object(service,'ProcessWatch'):
   instance.start_server('AV1',200,90)
  self.assertEqual(run.call_args.args[0][3:10],['install','200000000','200000000','0','90','1','1'])
 def test_output_depth_and_legacy_limit(self):
  self.assertEqual(service.validate_output_depth(10,True),10)
  self.assertEqual(service.validate_output_depth(8,False),8)
  for value,stock in ((10,False),(12,True),(True,True),('10',True)):
   with self.assertRaises(ValueError):service.validate_output_depth(value,stock)
  instance=self.make();instance.stock72=False
  with patch.object(instance,'stop_server') as stop:
   with self.assertRaisesRegex(RuntimeError,'Legacy AV1'):instance.switch('AV1',300,90)
   stop.assert_not_called()
 def test_stock72_480_mbps_10bit_install_args(self):
  instance=self.make();instance.stock72=True;instance.gop_seconds=1;instance.output_bit_depth=10
  instance.encoder_options=service.encoder_options(dict(preset=4,vbv_frames=16,multipass=2,cbr=1))
  instance.steam=pathlib.Path('Steam');instance.backend=pathlib.Path('CodecLab/Backend')
  with patch.object(service.subprocess,'Popen'),patch.object(service.subprocess,'run',return_value=MagicMock(returncode=0)) as run,patch.object(instance,'server_pid',return_value=42),patch.object(service,'ProcessWatch'):
   instance.start_server('AV1',480,90)
  self.assertEqual(run.call_args.args[0][11:],['4','16','2','1'])
  self.assertEqual(run.call_args.args[0][3:11],['install','480000000','480000000','0','90','1','1','10'])
 def test_stock72_10bit_sequence_and_capture(self):
  for depth,ctx in ((10,{'contexts':[{'output':{'fourcc':'AV01'},'capture':{'fourcc':'Q10C'}}]}),(10,{'contexts':[],'query_error':'pidfd_getfd errno 1'}),(8,{})):
   instance=self.make();instance.stock72=True;instance.gop_seconds=1;instance.output_bit_depth=10;instance.pid=73
   stock={'current_driver':'qcom-iris','client_trial_active':False,'open_decoder_users':[],'blocking_decoder_users':[]}
   trial={'current_driver':'qcom-iris','client_trial_active':True,'client_codec':'AV1','open_decoder_users':[{'patched_client':True}]}
   encoder={'errors':0,'initializes':1,'locks':1,'source_fps_num':90,'source_fps_den':1,'bitstream_bit_depth':depth}
   identity={'codec':'AV1','gop_seconds':1,'gop_frames':90,'average_bps':200000000,'peak_bps':200000000,'input_bit_depth':8,'output_bit_depth':10}
   with patch.object(instance,'update') as update,patch.object(instance,'cef'),patch.object(instance,'stop_server'),patch.object(instance,'action',side_effect=[{'inventory':stock},{'bound':True},{'capture_formats':['Q10C','NV12']},{'mounted':True},trial,ctx]),patch.object(instance,'save_host_settings'),patch.object(instance,'start_server'),patch.object(instance,'observe_frame_rate',return_value=90),patch.object(instance,'stats',side_effect=[encoder,identity,dict(encoder,locks=2)]),patch.object(service.time,'sleep'):
    if depth==8:
     with self.assertRaisesRegex(RuntimeError,'not 10-bit'):instance.switch('AV1',200,90)
    else:
     instance.switch('AV1',200,90)
     self.assertEqual(update.call_args.kwargs['state'],'ready')
     self.assertEqual(update.call_args.kwargs['capture_10bit_confirmed'],bool(ctx['contexts']))
     self.assertIn('Source remains 8-bit',update.call_args.kwargs['message'])
 def test_stock72_refuses_h264_before_stopping_stream(self):
  instance=self.make();instance.stock72=True
  with patch.object(instance,'stop_server') as stop:
   with self.assertRaisesRegex(RuntimeError,'AV1 or stock HEVC'):
    instance.switch('H.264',100,90)
   stop.assert_not_called()
 def test_stock72_trial_preserves_refresh_and_ceiling_limits(self):
  instance=self.make();instance.stock72=True
  with patch.object(instance,'stop_server') as stop:
   for target,fps in ((100,120),):
    with self.assertRaisesRegex(RuntimeError,'90 Hz'):
     instance.switch('AV1',target,fps)
   with self.assertRaises(ValueError):instance.switch('AV1',481,90)
   stop.assert_not_called()
 def test_codec_budget_is_not_fixed_so_steamvr_can_lower_it(self):
  instance=self.make();instance.steam=pathlib.Path(r'C:\Steam');instance.backend=pathlib.Path(r'C:\CodecLab\Backend')
  with patch.object(service.subprocess,'Popen'),patch.object(service.subprocess,'run',return_value=MagicMock(returncode=0)) as run,\
       patch.object(instance,'server_pid',return_value=42),patch.object(service,'ProcessWatch'):
   instance.start_server('H.264',300,90)
  self.assertEqual(run.call_args.args[0][3:9],['install','300000000','300000000','0','90','2'])
  self.assertEqual(instance.pid,42)
 def test_restore_after_steamvr_exit_does_not_relaunch_it(self):
  instance=self.make();instance.experimental=True
  inventory={'inventory':{'current_driver':'qcom-iris','client_trial_active':False}}
  with patch.object(instance,'stop_server') as stop,patch.object(instance,'cef'),patch.object(instance,'action',return_value=inventory),\
       patch.object(instance,'save_host_settings') as save,patch.object(instance,'start_server') as start:
   instance.recover(restart=False)
  stop.assert_called_once();save.assert_called_once_with('HEVC',300,90);start.assert_not_called()
  self.assertFalse(instance.experimental)
 def test_restore_without_an_active_experiment_leaves_steamvr_running(self):
  instance=self.make();instance.experimental=False
  inventory={'inventory':{'current_driver':'qcom-iris','client_trial_active':False}}
  with patch.object(instance,'stop_server') as stop,patch.object(instance,'action',return_value=inventory),\
       patch.object(instance,'save_host_settings') as save,patch.object(instance,'start_server') as start:
   instance.recover()
  stop.assert_not_called();save.assert_not_called();start.assert_not_called()
if __name__=='__main__':unittest.main()






