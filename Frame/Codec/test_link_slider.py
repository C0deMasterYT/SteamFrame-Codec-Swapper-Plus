"""Local-only schema tests. No installed SteamVR files are used."""
from pathlib import Path
import tempfile
import json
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


DYNAMIC = json.dumps([{"title": "#{vrlink}Settings_Title", "values": [
    {"name": "/settings/driver_vrlink/*", "type": "wildcard"}]}], indent=4).encode('utf-8')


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

    def test_dynamic_steam_link_page_preserves_the_wildcard_and_auto_condition(self):
        for schema in (DYNAMIC, DYNAMIC.replace(b'\n', b'\r\n'), b'\xef\xbb\xbf' + DYNAMIC.replace(b'\n', b'\r\n')):
            self.file.write_bytes(schema)
            self.assertIn('in memory', slider.check(self.root))
            self.apply()
            edited = self.file.read_bytes()
            controls = json.loads(edited)[0]['values']
            self.assertEqual(controls[1:], json.loads(schema)[0]['values'])
            self.assertEqual(controls[0]['name'], slider.TARGET)
            self.assertEqual(controls[0]['requires'], {slider.AUTO: False})
            self.assertEqual((controls[0]['min'],controls[0]['max']), (25,500))
            self.apply()
            self.assertEqual(self.file.read_bytes(), edited)
            self.apply(True)
            self.assertEqual(self.file.read_bytes(), schema)

    def test_dynamic_schemas_with_extra_controls_or_user_changes_are_not_replaced(self):
        for other in (DYNAMIC.replace(b'vrlink/*', b'unknown/*'),
                      DYNAMIC.replace(b'"values": [', b'"values": [{},')):
            with self.assertRaises(ValueError):
                slider.plan(other)
        self.file.write_bytes(DYNAMIC)
        self.apply()
        other = self.file.read_bytes() + b'\n'
        self.file.write_bytes(other)
        with self.assertRaises(ValueError):
            self.apply(True)
        self.assertEqual(self.file.read_bytes(), other)

    def test_setup_status_is_read_only_and_tracks_both_layouts(self):
        for raw in (EXAMPLE, DYNAMIC):
            self.file.write_bytes(raw)
            before = list(self.file.parent.iterdir())
            with patch('link_slider.os.replace') as replace:
                current = slider.status(self.root)
                replace.assert_not_called()
            self.assertTrue(current['install'])
            self.assertFalse(current['restore'])
            self.assertEqual(list(self.file.parent.iterdir()), before)
            self.assertEqual(self.file.read_bytes(), raw)
            self.apply()
            current = slider.status(self.root)
            self.assertFalse(current['install'])
            self.assertTrue(current['restore'])
            self.apply(True)
            self.assertTrue(slider.status(self.root)['install'])
            self.assertEqual(self.file.read_bytes(), raw)

    def test_setup_status_never_offers_restore_without_the_exact_backup(self):
        self.file.write_bytes(CHANGED)
        current = slider.status(self.root)
        self.assertFalse(current['install'] or current['restore'])
        self.file.write_bytes(EXAMPLE)
        self.apply()
        backup, = self.file.parent.glob('*.bak')
        backup.write_bytes(b'unrelated')
        with self.assertRaisesRegex(ValueError, 'backup mismatch'):
            slider.status(self.root)
        self.assertEqual(self.file.read_bytes(), CHANGED)
        self.assertEqual(backup.read_bytes(), b'unrelated')

    def test_build_preflight_only_reads_the_schema(self):
        with patch('link_slider.os.replace') as replace:
            self.assertIn('in memory', slider.check(self.root))
            replace.assert_not_called()
        self.assertEqual(self.file.read_bytes(), EXAMPLE)
        self.assertEqual(list(self.file.parent.iterdir()), [self.file])

    def test_wildcard_with_inherited_auto_reports_the_default_separately_from_the_range(self):
        self.file.write_bytes(DYNAMIC)
        defaults = self.file.with_name('default.vrsettings')
        raw = json.dumps({'driver_vrlink': {'displayFrequency': 90, 'automaticBandwidth': True,
                           'targetBandwidth': 200, 'recommendedBandwidthMbit': 200, '10bit': True,
                           'automaticStreamFormatWidth': True, 'streamFormatWidth': 1024}}).encode('utf-8-sig')
        defaults.write_bytes(raw)
        before = slider.check(self.root)
        self.assertIn('in memory', before)
        self.assertIn('defaults to Auto with a 200 Mbps target', before)
        self.assertIn('500 Mbps', before)
        self.assertEqual(self.file.read_bytes(), DYNAMIC)
        self.apply()
        installed = slider.check(self.root)
        self.assertIn('wildcard', installed)
        self.assertIn('Check the visible slider', installed)
        self.assertEqual(defaults.read_bytes(), raw)
        self.apply(True)
        self.assertEqual(self.file.read_bytes(), DYNAMIC)
        self.assertEqual(defaults.read_bytes(), raw)

    def test_unusable_driver_defaults_cannot_override_schema_verification(self):
        defaults = self.file.with_name('default.vrsettings')
        for raw in (b'{', b'null', b'{"driver_vrlink":{"targetBandwidth":200,"automaticBandwidth":"false"}}'):
            defaults.write_bytes(raw)
            result = slider.check(self.root)
            self.assertIn('in memory', result)
            self.assertNotIn('defaults to', result)
            self.assertEqual(defaults.read_bytes(), raw)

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
