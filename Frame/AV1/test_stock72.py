"""Stock 7.2 regression tests; no ioctls, real mount or module operation."""
import json
import pathlib
import struct
import tempfile
import unittest
from unittest.mock import patch, Mock

from stock72 import root_stock72 as stock


class Stock72Tests(unittest.TestCase):
    def test_startup_check_is_read_only_and_requires_stock_iris_and_client(self):
        with patch.object(stock, 'stock_guard') as guard, patch.object(stock.Session, 'stock_client') as client, \
             patch.object(stock.Session, 'prepare') as prepare, patch.object(stock.Session, 'cleanup') as cleanup:
            self.assertEqual(stock.check_stock_read_only(), 'stock-verified')
            client.side_effect = RuntimeError('unexpected mount')
            self.assertEqual(stock.check_stock_read_only(), 'stock-unverified')
            client.side_effect = None
            guard.side_effect = OSError('unavailable')
            self.assertEqual(stock.check_stock_read_only(), 'stock-unverified')
            prepare.assert_not_called()
            cleanup.assert_not_called()

    def test_capture_capability_query_reports_formats_without_mutation(self):
        session = stock.Session()
        with patch.object(stock, 'stock_guard'), patch.object(stock, 'command', return_value="[0]: 'NV12'\n[1]: 'Q10C'\n[2]: 'P010'") as command:
            self.assertEqual(session.capture_capabilities()['capture_formats'], ['NV12','Q10C','P010'])
            command.assert_called_once_with(['v4l2-ctl','-d',str(stock.DECODER),'--list-formats'])

    def test_leftover_sudo_newline_and_buffered_request(self):
        reader = stock.RequestReader(7)
        chunk = b'\n\r\n {"action":"inventory"}\n{"action":"prepare"}\n'
        with patch.object(stock.select, 'select', return_value=([7], [], [])) as ready, \
             patch.object(stock.os, 'read', return_value=chunk) as read:
            self.assertEqual(json.loads(reader.read(1)), {'action': 'inventory'})
            self.assertEqual(json.loads(reader.read(1)), {'action': 'prepare'})
            ready.assert_called_once()
            read.assert_called_once()

    def test_partial_request_then_timeout_or_completion(self):
        reader = stock.RequestReader(7)
        with patch.object(stock.select, 'select', side_effect=[([7], [], []), ([], [], []), ([7], [], [])]), \
             patch.object(stock.os, 'read', side_effect=[b'{"action":', b'"inventory"}\n']):
            self.assertEqual(reader.read(1), b'')
            self.assertEqual(json.loads(reader.read(1)), {'action': 'inventory'})

    def test_request_reader_refuses_oversized_lines(self):
        reader = stock.RequestReader(7)
        with patch.object(stock.select, 'select', return_value=([7], [], [])), \
             patch.object(stock.os, 'read', return_value=b'x' * 4096):
            with self.assertRaisesRegex(RuntimeError, 'Oversized request'):
                reader.read(1)

    def test_request_reader_eof_is_not_blank_line(self):
        reader = stock.RequestReader(7)
        with patch.object(stock.select, 'select', return_value=([7], [], [])), \
             patch.object(stock.os, 'read', side_effect=[b'\n', b'']):
            self.assertIsNone(reader.read(1))

    def test_request_reader_rejects_unterminated_eof(self):
        reader = stock.RequestReader(7)
        with patch.object(stock.select, 'select', return_value=([7], [], [])), \
             patch.object(stock.os, 'read', side_effect=[b'{"action":', b'']):
            with self.assertRaisesRegex(RuntimeError, 'Unterminated request'):
                reader.read(1)

    def test_patch_is_exact_and_rejects_modified_input(self):
        data = bytearray(0x36000)
        data[:6] = b'\x7fELF\x02\x01'
        struct.pack_into('<H', data, 18, 183)
        struct.pack_into('<Q', data, 32, 64)
        struct.pack_into('<HH', data, 54, 56, 1)
        struct.pack_into('<IIQQQQ', data, 64, 1, 5, 0, 0, 0, len(data))
        result = bytearray(data)
        for offset, before, after in stock.PATCHES:
            struct.pack_into('<I', data, offset, before)
            struct.pack_into('<I', result, offset, after)
        with patch.object(stock, 'CLIENT_STOCK_SHA', stock.digest(data)), \
             patch.object(stock, 'CLIENT_TRIAL_SHA', stock.digest(result)):
            self.assertEqual(stock.make_client(data), result)
            data[1000] ^= 1
            with self.assertRaisesRegex(RuntimeError, 'fingerprint'):
                stock.make_client(data)

    def test_mount_and_restore_only_exact_candidate(self):
        with tempfile.TemporaryDirectory() as directory:
            session = stock.Session()
            session.prepared = True
            session.decoder = 7
            session.source = pathlib.Path(directory) / 'candidate'
            candidate = b'candidate'
            session.source.write_bytes(candidate)
            state = {'mounted': False}
            def command(args, **kwargs):
                if args[0] == 'v4l2-ctl':
                    return "'AV01'"
                if args[0] == 'mount':
                    self.assertEqual(args[1:], ['--bind', str(session.source), str(stock.CLIENT)])
                    state['mounted'] = True
                elif args[0] == 'umount':
                    self.assertEqual(args[1:], [str(stock.CLIENT)])
                    state['mounted'] = False
                else:
                    self.fail('Unexpected command: ' + str(args))
            def digest(path):
                if path == session.source or state['mounted']:
                    return stock.digest(candidate)
                return stock.CLIENT_STOCK_SHA
            with patch.object(stock, 'stock_guard', return_value=(7, 'decoder')), \
                 patch.object(stock, 'read_digest', side_effect=digest), \
                 patch.object(stock, 'CLIENT_TRIAL_SHA', stock.digest(candidate)), \
                 patch.object(stock, 'client_mount_count', side_effect=lambda: int(state['mounted'])), \
                 patch.object(stock, 'file_identity', return_value=(1, 2)), \
                 patch.object(stock, 'command', side_effect=command), \
                 patch.object(session, 'decoder_users', return_value=[]), \
                 patch.object(session, 'stop_patched_processes'):
                self.assertTrue(session.client_av1()['mounted'])
                self.assertTrue(session.attempted)
                self.assertTrue(session.client_stock()['restored'])
                self.assertFalse(state['mounted'])
                self.assertFalse(session.attempted)

    def test_foreign_mount_is_never_removed(self):
        session = stock.Session()
        with patch.object(stock, 'client_mount_count', return_value=1), \
             patch.object(stock, 'command') as command:
            with self.assertRaisesRegex(RuntimeError, 'Unexpected VRLink mount'):
                session.client_stock()
            command.assert_not_called()

    def test_busy_decoder_refuses_activation(self):
        session = stock.Session()
        session.prepared = True
        session.decoder = 7
        with patch.object(stock, 'stock_guard', return_value=(7, 'decoder')), \
             patch.object(session, 'stock_client'), \
             patch.object(session, 'decoder_users', return_value=[{'pid': 73, 'comm': 'vrlink'}]), \
             patch.object(stock, 'command') as command:
            with self.assertRaisesRegex(RuntimeError, 'in use.*73.*vrlink'):
                session.client_av1()
            command.assert_not_called()

    def test_decoder_classification_checks_vrlink_inode_before_ui_name(self):
        process = pathlib.Path('/proc/3069')
        with patch.object(stock, 'file_identity', return_value=(1, 2)), \
             patch.object(stock.os, 'readlink', return_value='/steam/bin/steamwebhelper') as link:
            self.assertEqual(stock.decoder_user_kind(process, 'steamwebhelper', (1, 2), (1, 3)), 'stock-vrlink')
            link.assert_not_called()
        with patch.object(stock, 'file_identity', return_value=(1, 3)):
            self.assertEqual(stock.decoder_user_kind(process, 'steamwebhelper', (1, 2), (1, 3)), 'trial-vrlink')
        with patch.object(stock, 'file_identity', return_value=(1, 4)), \
             patch.object(stock.os, 'readlink', return_value='/steam/bin/steamwebhelper'):
            self.assertEqual(stock.decoder_user_kind(process, 'steamwebhelper', (1, 2), (1, 3)), 'steamwebhelper')
        with patch.object(stock, 'file_identity', return_value=(1, 4)), \
             patch.object(stock.os, 'readlink', return_value='/steam/bin/something-else'):
            self.assertEqual(stock.decoder_user_kind(process, 'steamwebhelper', (1, 2), (1, 3)), 'unknown')

    def test_shared_ui_context_permitted_only_on_m2m_decoder(self):
        session = stock.Session()
        session.prepared = True
        session.decoder = 7
        ui = {'pid': 3069, 'comm': 'steamwebhelper', 'decoder_user': 'steamwebhelper'}
        with patch.object(stock, 'stock_guard', return_value=(7, 'decoder')), \
             patch.object(session, 'stock_client'), \
             patch.object(session, 'decoder_users', return_value=[ui]), \
             patch.object(stock, 'command', side_effect=['Device Caps : 0x04204000\n', "'AV01'"]) as command:
            self.assertTrue(session.load_av1()['bound'])
            self.assertEqual(command.call_args_list[0].args[0][-1], '--info')
            self.assertEqual(command.call_args_list[1].args[0][-1], '--list-formats-out')
        with patch.object(stock, 'stock_guard', return_value=(7, 'decoder')), \
             patch.object(session, 'stock_client'), \
             patch.object(session, 'decoder_users', return_value=[ui]), \
             patch.object(stock, 'command', return_value='Capabilities : 0x84204000\nDevice Caps : 0x04000000\n') as command:
            with self.assertRaisesRegex(RuntimeError, 'shared multiplanar'):
                session.load_av1()
            command.assert_called_once()

    def test_ui_context_does_not_allow_existing_vrlink_or_unknown_user(self):
        session = stock.Session()
        session.prepared = True
        session.decoder = 7
        ui = {'pid': 3069, 'comm': 'steamwebhelper', 'decoder_user': 'steamwebhelper'}
        for kind in ('stock-vrlink', 'trial-vrlink', 'unknown', None):
            with patch.object(stock, 'stock_guard', return_value=(7, 'decoder')), \
                 patch.object(session, 'stock_client'), \
                 patch.object(session, 'decoder_users', return_value=[ui, {'pid': 73, 'decoder_user': kind}]), \
                 patch.object(stock, 'command') as command:
                with self.assertRaisesRegex(RuntimeError, 'in use.*73'):
                    session.load_av1()
                command.assert_not_called()

    def test_changed_decoder_identity_is_distinct_from_busy_decoder(self):
        session = stock.Session()
        session.prepared = True
        session.decoder = 7
        with patch.object(stock, 'stock_guard', return_value=(8, 'decoder')), \
             patch.object(session, 'stock_client'), \
             patch.object(session, 'decoder_users') as users, \
             patch.object(stock, 'command') as command:
            with self.assertRaisesRegex(RuntimeError, 'identity changed.*7.*8'):
                session.load_av1()
            users.assert_not_called()
            command.assert_not_called()

    def test_unknown_kernel_refuses_before_file_operations(self):
        with patch.object(stock.os, 'uname', return_value=Mock(release='other'), create=True), \
             patch.object(stock, 'read_digest') as read:
            with self.assertRaisesRegex(RuntimeError, 'Unsupported kernel'):
                stock.stock_guard()
            read.assert_not_called()

    def test_missing_module_pin_refuses_before_file_operations(self):
        with patch.object(stock.os, 'uname', return_value=Mock(release=stock.RELEASE), create=True), \
             patch.object(stock, 'MODULE_SHA', 'PENDING'), patch.object(stock, 'read_digest') as read:
            with self.assertRaisesRegex(RuntimeError, 'fingerprint has not been pinned'):
                stock.stock_guard()
            read.assert_not_called()

    def test_pinned_stock_module_and_firmware_match(self):
        self.assertEqual(stock.MODULE_SHA, 'cfebf91d498c1732353492cf0188e1ff4841cc702b954a8ec846604aa25fa0f8')
        with patch.object(stock.os, 'uname', return_value=Mock(release=stock.RELEASE), create=True), \
             patch.object(pathlib.Path, 'is_dir', return_value=True), \
             patch.object(pathlib.Path, 'exists', return_value=False), \
             patch.object(stock, 'read_digest', side_effect=[stock.MODULE_SHA, stock.FIRMWARE_SHA]) as read, \
             patch.object(stock, 'decoder_info', return_value=(7, 'decoder')) as decoder:
            self.assertEqual(stock.stock_guard(), (7, 'decoder'))
            self.assertEqual([call.args[0] for call in read.call_args_list], [stock.MODULE, stock.FIRMWARE])
            decoder.assert_called_once()

    def test_changed_stock_module_or_firmware_refuses_before_decoder(self):
        for hashes in (['0' * 64], [stock.MODULE_SHA, '0' * 64]):
            with self.subTest(hashes=hashes), \
                 patch.object(stock.os, 'uname', return_value=Mock(release=stock.RELEASE), create=True), \
                 patch.object(pathlib.Path, 'is_dir', return_value=True), \
                 patch.object(pathlib.Path, 'exists', return_value=False), \
                 patch.object(stock, 'read_digest', side_effect=hashes), \
                 patch.object(stock, 'decoder_info') as decoder:
                with self.assertRaisesRegex(RuntimeError, 'Stock module or firmware fingerprint changed'):
                    stock.stock_guard()
                decoder.assert_not_called()

    def test_owned_busy_mount_retries_without_forced_detach(self):
        session = stock.Session()
        with patch.object(session, 'own_mount', return_value=True), \
             patch.object(session, 'stop_patched_processes'), \
             patch.object(session, 'stock_client'), \
             patch.object(stock, 'command', side_effect=[RuntimeError('umount failed: target is busy.'), '']) as command, \
             patch.object(stock.time, 'sleep'):
            self.assertTrue(session.client_stock()['restored'])
        self.assertEqual(command.call_count, 2)
        self.assertEqual(command.call_args.args[0], ['umount', str(stock.CLIENT)])

    def test_owned_busy_mount_refuses_changed_identity_on_retry(self):
        session = stock.Session()
        with patch.object(session, 'own_mount', side_effect=[True, True, False]), \
             patch.object(session, 'stop_patched_processes'), \
             patch.object(stock, 'command', side_effect=RuntimeError('umount failed: target is busy.')) as command, \
             patch.object(stock.time, 'sleep'):
            with self.assertRaisesRegex(RuntimeError, 'mount unexpectedly changed'):
                session.client_stock()
        command.assert_called_once()

    def test_close_acknowledges_only_verified_restoration(self):
        session = stock.Session()
        with patch.object(session, 'cleanup') as cleanup, patch.object(session, 'stock_client') as verify:
            result = session.close()
            cleanup.assert_called_once()
            verify.assert_called_once()
            self.assertEqual(result, {'closed': True, 'stock_client_verified': True, 'sha256': stock.CLIENT_STOCK_SHA})
        with patch.object(session, 'cleanup', side_effect=RuntimeError('mount still in use')), patch.object(session, 'stock_client') as verify:
            with self.assertRaisesRegex(RuntimeError, 'mount still in use'):
                session.close()
            verify.assert_not_called()

    def test_close_refuses_ack_when_stock_fingerprint_is_unverified(self):
        session = stock.Session()
        with patch.object(session, 'cleanup'), patch.object(session, 'stock_client', side_effect=RuntimeError('unexpected fingerprint')):
            with self.assertRaisesRegex(RuntimeError, 'unexpected fingerprint'):
                session.close()

    def test_mount_failure_rolls_back_attempt(self):
        with tempfile.TemporaryDirectory() as directory:
            session = stock.Session()
            session.source = pathlib.Path(directory) / 'candidate'
            session.source.write_bytes(b'candidate')
            with patch.object(session, 'load_av1'), \
                 patch.object(stock, 'read_digest', return_value=stock.CLIENT_TRIAL_SHA), \
                 patch.object(stock, 'command', side_effect=RuntimeError('mount failed')), \
                 patch.object(session, 'client_stock') as restore:
                with self.assertRaisesRegex(RuntimeError, 'mount failed'):
                    session.client_av1()
                restore.assert_called_once()


if __name__ == '__main__':
    unittest.main()




