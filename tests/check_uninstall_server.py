"""Root/Linux-only isolated path tests. All systemctl calls are mocked."""
import importlib.util
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

source=Path(os.environ.get('DBMONITOR_UNINSTALL_SCRIPT',str(Path(__file__).resolve().parents[1]/'release/templates/server/uninstall-server.py')))
spec=importlib.util.spec_from_file_location('uninstall',source);module=importlib.util.module_from_spec(spec);spec.loader.exec_module(module)

@unittest.skipUnless(hasattr(os,'getuid') and os.getuid()==0,'root Linux fixture required')
class UninstallChecks(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory(prefix='dbmonitor-uninstall-unit-');self.base=Path(self.temp.name)
        self.app=self.base/'app';self.config=self.base/'config';self.data=self.base/'data'
        for root in (self.app,self.config,self.data):root.mkdir(mode=0o700)
        for component in ('portal','receiver'):
            (self.app/component).mkdir();(self.config/component).mkdir();(self.data/component).mkdir()
            for suffix in ('','.dll'):(self.app/component/('DBMonitor.'+component.capitalize()+suffix)).write_text('fixture')
        (self.data/'control').mkdir()
        self.info={'version':'1.1.0','appDirectory':str(self.app),'configDirectory':str(self.config),'dataDirectory':str(self.data),'servicePrefix':'dbmuunit','units':['dbmuunit-portal.service','dbmuunit-receiver.service']}
        self.metadata=self.config/'installation.json';self.write_info()
        shared={'databasePath':str(self.data/'receiver/metrics.db'),'controlDatabasePath':str(self.data/'control/control.db')}
        (self.config/'portal/portal.json').write_text(json.dumps(dict(shared,stateDirectory=str(self.data/'portal'))))
        (self.config/'receiver/receiver.json').write_text(json.dumps(dict(shared,readTokenFile=str(self.config/'receiver/read.token'))))
        self.mock=patch.object(module,'run',return_value='FragmentPath=\nDropInPaths=\nLoadState=not-found\n');self.run=self.mock.start()
    def tearDown(self):self.mock.stop();self.temp.cleanup()
    def write_info(self):self.metadata.write_text(json.dumps(self.info));self.metadata.chmod(0o600)
    def plan(self,purge=False):return module.plan(self.metadata,purge)
    def test_default_removes_only_app(self):self.assertEqual(self.plan()['remove'],[self.app])
    def test_purge_is_three_recorded_roots(self):self.assertEqual(self.plan(True)['remove'],[self.app,self.data,self.config])
    def test_dangerous_system_root(self):
        self.info['appDirectory']='/var/lib';self.write_info()
        with self.assertRaisesRegex(ValueError,'Unsafe'):self.plan()
    def test_overlapping_roots(self):
        self.info['appDirectory']=str(self.data);self.write_info()
        with self.assertRaisesRegex(ValueError,'overlap'):self.plan()
    def test_metadata_wrong_location(self):
        extra=self.base/'installation.json';extra.write_text(json.dumps(self.info));extra.chmod(0o600)
        with self.assertRaisesRegex(ValueError,'inside its recorded'):module.plan(extra)
    def test_writable_metadata(self):
        self.metadata.chmod(0o666)
        with self.assertRaisesRegex(ValueError,'protected'):self.plan()
    def test_wrong_service_names(self):
        self.info['units']=['ssh.service','dbmuunit-receiver.service'];self.write_info()
        with self.assertRaisesRegex(ValueError,'Unexpected recorded'):self.plan()
    def test_wrong_version(self):
        self.info['version']='other';self.write_info()
        with self.assertRaisesRegex(ValueError,'Only recorded|version is not supported'):self.plan()
    def test_external_database(self):
        path=self.config/'portal/portal.json';data=json.loads(path.read_text());data['databasePath']='/other/data.db';path.write_text(json.dumps(data))
        with self.assertRaisesRegex(ValueError,'External/custom'):self.plan(True)
    def test_nested_symlink(self):
        (self.app/'portal/escape').symlink_to('/etc',target_is_directory=True)
        with self.assertRaisesRegex(ValueError,'Symlink'):self.plan()
    def test_symlink_ancestor(self):
        link=self.base/'alias';link.symlink_to(self.base,target_is_directory=True)
        with self.assertRaisesRegex(ValueError,'Unsafe|Symlink'):module.safe_root(str(link/'app'))
    def test_mountpoint(self):
        with patch.object(module,'mounted_paths',return_value=[self.app/'portal']):
            with self.assertRaisesRegex(ValueError,'Mounted'):self.plan()
    def test_unexpected_app_top_level(self):
        (self.app/'unrelated.txt').write_text('keep')
        with self.assertRaisesRegex(ValueError,'Unexpected top-level'):self.plan()
    def test_unexpected_private_root_content_blocks_purge(self):
        (self.data/'external-backup').mkdir()
        with self.assertRaisesRegex(ValueError,'Unexpected top-level data'):self.plan(True)
    def test_unexpected_private_root_content_allowed_for_keep(self):
        (self.data/'external-backup').mkdir();self.assertEqual(self.plan()['remove'],[self.app])
    def test_changed_service_fragment(self):
        self.run.return_value='FragmentPath=/etc/systemd/system/ssh.service\nDropInPaths=\nLoadState=loaded\n'
        with self.assertRaisesRegex(ValueError,'Unexpected unit location'):self.plan()
    def test_service_overrides(self):
        self.run.return_value='FragmentPath=\nDropInPaths=/etc/systemd/system/example.conf\nLoadState=loaded\n'
        with self.assertRaisesRegex(ValueError,'local overrides'):self.plan()
    def test_valid_unit_text(self):
        path=self.base/'portal.service';path.write_text(f'[Service]\nUser=dbmuunit-portal\nGroup=dbmuunit-data\nWorkingDirectory={self.app}/portal\nExecStart={self.app}/portal/DBMonitor.Portal --urls https://127.0.0.1:18443\nEnvironment=DBMONITOR_PORTAL_CONFIG={self.config}/portal/portal.json\n')
        self.assertIn('DBMonitor.Portal',module.unit_text(path,'portal',self.info,self.plan()['roots']))
    def test_wrong_unit_executable(self):
        path=self.base/'portal.service';path.write_text(f'[Service]\nUser=dbmuunit-portal\nGroup=dbmuunit-data\nWorkingDirectory={self.app}/portal\nExecStart=/usr/bin/unrelated\nEnvironment=DBMONITOR_PORTAL_CONFIG={self.config}/portal/portal.json\n')
        with self.assertRaisesRegex(ValueError,'executable differs'):module.unit_text(path,'portal',self.info,self.plan()['roots'])
    def test_receipt_records_original_installation(self):
        plan=self.plan();module.write_receipt(plan,'planned');receipt=module.protected_json(self.config/module.RECEIPT)
        self.assertEqual(receipt['metadataHash'],plan['metadataHash']);self.assertEqual((self.config/module.RECEIPT).stat().st_mode&0o777,0o600)
    def test_invalid_receipt(self):
        p=self.config/module.RECEIPT;p.write_text(json.dumps({'product':'DBMonitor','metadataHash':'different'}));p.chmod(0o600)
        with self.assertRaisesRegex(ValueError,'another installation'):self.plan()
    def test_private_symlink_blocks_purge(self):
        (self.data/'portal/escape').symlink_to('/etc',target_is_directory=True)
        with self.assertRaisesRegex(ValueError,'Symlink'):self.plan(True)
    def test_dry_run_writes_nothing(self):
        with patch('sys.argv',['uninstall','--installation',str(self.metadata),'--purge','--dry-run']),patch.object(module,'write_receipt') as receipt:
            module.main();receipt.assert_not_called()
        self.assertTrue(self.app.exists());self.assertTrue(self.data.exists())
    def test_purge_wrong_confirmation_writes_nothing(self):
        with patch('sys.argv',['uninstall','--installation',str(self.metadata),'--purge','--confirm-purge','wrong']),patch.object(module,'write_receipt') as receipt:
            with self.assertRaisesRegex(ValueError,'--confirm-purge'):module.main()
            receipt.assert_not_called()

if __name__=='__main__':unittest.main(verbosity=2)
