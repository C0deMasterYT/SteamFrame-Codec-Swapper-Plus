"""Contract between the driver resources and the tray. No installed files are touched."""
import json
from pathlib import Path
import unittest


class SteamVrPageTests(unittest.TestCase):
    def setUp(self):
        self.resources = Path(__file__).resolve().parents[2] / 'CodecSwapper' / 'DriverResources'
        self.page, = self.load('settings/settingsschema.vrsettings')
        self.defaults = self.load('settings/default.vrsettings')['driver_steamframe']
        self.labels = self.load('localization/localization_en_us.json')

    def load(self, relative):
        return json.loads((self.resources / relative).read_text(encoding='utf-8'))

    def test_steamvr_resources_have_labels_and_valid_slider_ranges(self):
        self.assertTrue(self.page['show_without_hmd'])
        self.assertEqual(self.load('localization/localization.json')['en_US'],
                         '{steamframe}/localization/localization_en_us.json')
        self.assertIn(self.page['title'].removeprefix('#{steamframe}'), self.labels)
        controls = self.page['values']
        names = [item['name'] for item in controls]
        self.assertEqual(len(set(names)), len(names))
        for item in controls:
            self.assertTrue(item['name'].startswith('/settings/driver_steamframe/'))
            key = item['name'].rsplit('/', 1)[1]
            for label in ('label', 'on_label', 'off_label'):
                if label in item:
                    self.assertIn(item[label].removeprefix('#{steamframe}'), self.labels)
            for required in item.get('requires', {}):
                self.assertIn(required, names)
            if item['control'] == 'slider':
                self.assertEqual(item['type'], 'float')
                self.assertIs(type(self.defaults[key]), float)
                self.assertTrue(item['min'] <= self.defaults[key] <= item['max'])
                self.assertEqual(item['decimals'], 0)
            else:
                self.assertEqual(item['control'], 'toggle')
                self.assertIs(type(self.defaults[key]), bool)

    def test_panel_owns_no_steam_link_keys_and_actions_default_off(self):
        keys = {item['name'].rsplit('/', 1)[1] for item in self.page['values']}
        self.assertEqual(keys, {'useAv1','baseH264','tenBit','gopSeconds','cbr','preset','vbvFrames',
                                'multipass','hud','right','autoShow','record','review','reset'})
        self.assertEqual(keys | {'profileSchema'}, set(self.defaults))
        self.assertEqual(self.defaults['profileSchema'], 1)
        for key in ('useAv1', 'baseH264', 'reset', 'record', 'review'):
            self.assertFalse(self.defaults[key])
