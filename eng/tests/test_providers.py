"""Reject missing fixtures, external endpoints, skipped cases and misleading native success."""
from pathlib import Path
import sys
import tempfile
import unittest
import xml.etree.ElementTree as E

sys.path.insert(0, str(Path(__file__).parents[1]))
import providers


class ProviderGateTests(unittest.TestCase):
    def environment(self):
        return {name: ('mongodb://user:test-password@127.0.0.1:27017/?authSource=admin' if 'MONGODB' in name else
                       '127.0.0.1:6379,password=test-password' if 'REDIS' in name else
                       'Host=localhost;Database=pangolease_functional_fixture;Password=test-password' if 'POSTGRES' in name else
                       'Server=tcp:127.0.0.1,1433;Database=pangolease_functional_fixture;Password=test-password')
                for name in providers.REQUIRED}

    def test_complete_loopback_fixture_configuration_is_accepted(self):
        providers.validate_environment(self.environment())

    def test_missing_provider_is_not_optional(self):
        for missing in providers.REQUIRED:
            value = self.environment()
            del value[missing]
            with self.subTest(missing=missing), self.assertRaises(ValueError):
                providers.validate_environment(value)

    def test_one_external_endpoint_blocks_each_provider(self):
        for name in providers.REQUIRED:
            value = self.environment()
            value[name] = value[name].replace('127.0.0.1', 'external.example').replace('localhost', 'external.example')
            with self.subTest(name=name), self.assertRaises(ValueError):
                providers.validate_environment(value)

    def test_multiple_mongo_seeds_must_all_be_loopback(self):
        value = self.environment()
        value['PANGOLEASE_MONGODB_REPLICA_SET_CONNECTION_STRING'] = 'mongodb://127.0.0.1:27017,external.example:27018/?replicaSet=rs0'
        with self.assertRaises(ValueError):
            providers.validate_environment(value)

    def trx(self, cases=None, passed='10', skipped='0'):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = E.Element('TestRun')
        E.SubElement(E.SubElement(root, 'ResultSummary'), 'Counters', total='10', executed='10', passed=passed, failed='0', notExecuted=skipped)
        results = E.SubElement(root, 'Results')
        for name, outcome in (cases or [(name, 'Passed') for name in sorted(providers.expected_cases())]):
            E.SubElement(results, 'UnitTestResult', testName=name, outcome=outcome)
        path = Path(directory.name) / 'providers.trx'
        E.ElementTree(root).write(path)
        return path

    def test_exact_complete_original_outcomes_are_required(self):
        self.assertEqual(10, providers.qualify_results(self.trx())['passed'])

    def test_native_success_with_skips_or_partial_outcomes_is_rejected(self):
        for passed, skipped in [('5', '5'), ('9', '1')]:
            with self.subTest(passed=passed), self.assertRaises(ValueError):
                providers.qualify_results(self.trx(passed=passed, skipped=skipped))
        names = sorted(providers.expected_cases())
        for cases in [[(name, 'Passed') for name in names[:-1]],
                      [(name, 'Passed') for name in names[:-1]] + [(names[0], 'Passed')],
                      [(name, 'Passed') for name in names[:-1]] + [('Another.Test', 'Passed')],
                      [(name, 'Passed') for name in names[:-1]] + [(names[-1], 'NotExecuted')]]:
            with self.subTest(cases=cases[-1]), self.assertRaises(ValueError):
                providers.qualify_results(self.trx(cases=cases))

    def test_credentials_are_removed_from_diagnostics(self):
        environment = self.environment()
        environment['PANGOLEASE_MONGODB_CONNECTION_STRING'] = 'mongodb://u:encoded%21password@127.0.0.1:27017/'
        value = ' '.join(environment.values()) + ' encoded!password test-password encoded%21password'
        cleaned = providers.sanitize(value, providers.redactions(environment))
        for secret in [*environment.values(), 'encoded!password', 'test-password', 'encoded%21password']:
            self.assertNotIn(secret, cleaned)


if __name__ == '__main__':
    unittest.main()
