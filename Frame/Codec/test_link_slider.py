"""Local-only schema tests. No installed SteamVR files are used."""
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import link_slider as slider

EXAMPLE = (b'\xef\xbb\xbf{\r\n'
           b'// "max":350\r\n'
           b'"pages":[{"controls":['
           b'{"name":"unrelated","max":350,"value":"a//b,} and /* c */"},'
           b'{"min":25,"max" /* limit */ : 350, "decimals":0,'
           b'"requires":{"/settings/driver_vrlink/automaticBandwidth":false},'
           b'"name":"/settings/driver_vrlink/targetBandwidth","control":"slider",'
           b'"detent":"/driver_vrlink/network_tested_bandwidth"},'
           b'{"name":"/settings/driver_vrlink/streamFormatWidth","max":1344},'
           b']}]}\r\n')
CHANGED = EXAMPLE.replace(b': 350,', b': 500,')


class SteamLinkSliderTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name)
        self.file = self.root / slider.SCHEMA
        self.file.parent.mkdir(parents=True)
        self.file.write_bytes(EXAMPLE)

    def apply(self, restore=False, stopped=lambda: None):
        return slider.change(self.root, restore, stopped)

    def test_only_numeric_max_changes_and_auto_is_intact(self):
        self.assertEqual(slider.plan(EXAMPLE), CHANGED)
        self.assertNotEqual(EXAMPLE, CHANGED)
        self.assertEqual(slider.plan(CHANGED, restore=True), EXAMPLE)
        self.assertEqual(slider.plan(EXAMPLE.replace(b': 350,', b': 350.0,')),
                         CHANGED.replace(b': 500,', b': 500.0,'))

    def test_backup_round_trip_is_idempotent(self):
        self.apply()
        self.apply()
        self.assertEqual(self.file.read_bytes(), CHANGED)
        self.assertEqual([p.read_bytes() for p in self.file.parent.glob('*.bak')], [EXAMPLE])
        self.apply(True)
        self.apply(True)
        self.assertEqual(self.file.read_bytes(), EXAMPLE)

    def test_rejects_unknown_controls_ambiguity_or_custom_limits(self):
        for broken in (b'{', b'[]', b'[' + EXAMPLE[3:] + b',' + EXAMPLE[3:] + b']',
                       EXAMPLE.replace(b'350', b'1000'), EXAMPLE.replace(b'slider', b'menu'),
                       EXAMPLE.replace(b'false', b'true'), EXAMPLE.replace(b'"min":25', b'"min":25,"min":25'),
                       EXAMPLE.replace(b'targetBandwidth', b'someOtherOption'),
                       EXAMPLE.replace(b'"decimals":0', b'"step":10')):
            with self.subTest(data=broken[:128]):
                self.file.write_bytes(broken)
                with self.assertRaises(ValueError):
                    self.apply()
                self.assertEqual(self.file.read_bytes(), broken)
                self.assertFalse(list(self.file.parent.glob('*.bak')))

    def test_does_not_claim_or_undo_preexisting_500_slider(self):
        self.file.write_bytes(CHANGED)
        self.apply()
        with self.assertRaises(ValueError):
            self.apply(True)
        self.assertEqual(self.file.read_bytes(), CHANGED)

    def test_bad_backup_and_steam_updates_block_restore(self):
        self.apply()
        self.file.write_bytes(CHANGED + b'\n')
        with self.assertRaises(ValueError):
            self.apply(True)
        self.assertEqual(self.file.read_bytes(), CHANGED + b'\n')
        self.file.write_bytes(CHANGED)
        next(self.file.parent.glob('*.bak')).write_bytes(b'bad')
        with self.assertRaises(ValueError):
            self.apply(True)
        self.assertEqual(self.file.read_bytes(), CHANGED)

    def test_concurrent_edit_preserved(self):
        checks = []
        def check():
            if checks:
                self.file.write_bytes(b'new version')
            checks.append(1)
        with self.assertRaises(RuntimeError):
            self.apply(stopped=check)
        self.assertEqual(self.file.read_bytes(), b'new version')

    def test_steamvr_restarts_before_replace(self):
        with patch('link_slider.os.replace') as replace:
            with self.assertRaises(RuntimeError):
                self.apply(stopped=unittest.mock.Mock(side_effect=[None, RuntimeError('running')]))
            replace.assert_not_called()
        self.assertEqual(self.file.read_bytes(), EXAMPLE)

    def test_failed_write_leaves_the_original(self):
        with patch('link_slider.os.replace', side_effect=PermissionError()):
            with self.assertRaises(PermissionError):
                self.apply()
        self.assertEqual(self.file.read_bytes(), EXAMPLE)
