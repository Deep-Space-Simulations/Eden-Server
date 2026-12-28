"""Exercise the Eden adapter without loading game modules. See docs/protocol/agents.md."""
import os
from pathlib import Path
import runpy
from types import SimpleNamespace
import unittest
from unittest.mock import patch


builder = runpy.run_path(str(Path(os.environ.get('EDEN_FIT_TOOLS', Path(__file__).resolve().parents[3] / 'tools'))
                             / 'Build-SkillClient.py'))
module = 'objectives/client/objective_task/fitting.pyj'


def native(task, type_id=None):
    if type_id:
        if type_id == 453:
            task.completed = True
    else:
        task.completed = bool(task.dogma)


class WeaponTest(unittest.TestCase):
    def setUp(self):
        self.task = SimpleNamespace(is_active=True, completed=False, dogma=[])
        self.session = SimpleNamespace(shipid=42)
        self.items = {42: [], 43: [453]}
        self.pending = []
        self.inventory = SimpleNamespace(GetInventoryFromId=lambda ship: SimpleNamespace(
            ListHardwareModules=lambda: [SimpleNamespace(typeID=t) for t in self.items[ship]]))
        scope = dict(sm=SimpleNamespace(GetService=lambda name: {'invCache': self.inventory}[name]),
                     session=self.session, evetypes=SimpleNamespace(IsWeaponModule=lambda t: t == 453))
        self.update = native
        if module in builder['WRAPPERS']:
            path, source = builder['WRAPPERS'][module]
            self.assertEqual(path, '<module>.FitWeaponTask._update')
            exec(source.replace('def _eden_original(self, type_id=None):\n        pass',
                                '_eden_original = native'), dict(scope, native=native), scope)
            self.update = scope['_update']
        modules = patch.dict('sys.modules', uthread=SimpleNamespace(new=self.pending.append),
                             blue=SimpleNamespace(pyos=SimpleNamespace(synchro=SimpleNamespace(SleepWallclock=lambda ms: None))))
        modules.start()
        self.addCleanup(modules.stop)

    def test_accept_group_before_dogma(self):
        self.items[42] = [453] * 3
        self.update(self.task)
        self.assertTrue(self.task.completed)
        self.items[42].clear()
        self.update(self.task)
        self.assertFalse(self.task.completed)

    def test_empty_fit_other_ship_and_normal_events(self):
        self.items[42] = [434]
        self.update(self.task)
        self.assertFalse(self.task.completed)
        self.update(self.task, 453)
        self.assertTrue(self.task.completed)
        self.update(self.task, 434)
        self.assertTrue(self.task.completed)
        self.task.dogma = [453]
        self.update(self.task)
        self.assertTrue(self.task.completed)

    def test_late_inventory(self):
        self.update(self.task)
        self.items[42] = [453]
        self.pending.pop()()
        self.assertTrue(self.task.completed)

    def test_cancel_or_change_ship(self):
        self.update(self.task)
        self.session.shipid = 43
        self.pending.pop()()
        self.assertFalse(self.task.completed)
        self.items[43] = []
        self.update(self.task)
        self.task.is_active = False
        self.items[43] = [453]
        self.pending.pop()()
        self.assertFalse(self.task.completed)


if __name__ == '__main__':
    unittest.main()
