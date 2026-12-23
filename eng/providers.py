"""Require all original functional provider cases on shared loopback fixtures; never publish."""
import argparse
import json
import os
from pathlib import Path
import re
import resource
import subprocess
import tempfile
from urllib.parse import unquote, urlsplit
import xml.etree.ElementTree as E

from verify import ROOT, version_arguments

REQUIRED = ('PANGOLEASE_MONGODB_CONNECTION_STRING', 'PANGOLEASE_MONGODB_REPLICA_SET_CONNECTION_STRING',
            'PANGOLEASE_MONGODB_STANDALONE_CONNECTION_STRING', 'PANGOLEASE_SQLSERVER_CONNECTION_STRING',
            'PANGOLEASE_POSTGRES_CONNECTION_STRING', 'PANGOLEASE_REDIS_CONNECTION_STRING')


def loopback(endpoint):
    value = endpoint.strip().lower()
    if value.startswith('tcp:'):
        value = value[4:]
    if value in ('localhost', '127.0.0.1', '::1', '[::1]'):
        return True
    return bool(re.fullmatch(r'(?:localhost|127\.0\.0\.1|\[::1\])[:,][0-9]{1,5}', value))


def validate_environment(environment):
    """Only report variable names; credentials and connection strings never enter diagnostics."""
    missing = [name for name in REQUIRED if not environment.get(name, '').strip()]
    if missing:
        raise ValueError('Missing shared-local provider variables: ' + ', '.join(missing))
    for name in REQUIRED:
        value = environment[name]
        if 'MONGODB' in name:
            parsed = urlsplit(value)
            hosts = parsed.netloc.rsplit('@', 1)[-1].split(',')
            valid = parsed.scheme == 'mongodb' and all(loopback(host) for host in hosts)
        elif name == 'PANGOLEASE_REDIS_CONNECTION_STRING':
            endpoints = [entry.strip() for entry in value.split(',') if '=' not in entry]
            valid = bool(endpoints) and all(loopback(host) for host in endpoints)
        else:
            fields = dict((key.strip().lower(), val.strip()) for part in value.split(';') if '=' in part
                          for key, val in [part.split('=', 1)])
            hosts = [fields[key] for key in ('server', 'data source', 'host') if key in fields]
            valid = bool(hosts) and all(loopback(host) for host in hosts)
        if not valid:
            raise ValueError('Shared-loopback provider endpoint required for ' + name)


def expected_cases():
    """Bind completeness to the original unmodified functional test source."""
    source = (ROOT / 'tests/PangoLease.FunctionalTests/DistributedProviderFunctionalTests.cs').read_text()
    names = re.findall(r'public async Task ([A-Za-z0-9_]+)\(', source)
    if len(names) != 10 or len(set(names)) != 10:
        raise ValueError('Review required: original provider case inventory changed.')
    return {'PangoLease.FunctionalTests.DistributedProviderFunctionalTests.' + name for name in names}


def qualify_results(path):
    """A native success code or a partial/skipped suite cannot establish full provider qualification."""
    root = E.parse(path).getroot()
    counters = root.find('.//{*}Counters')
    if counters is None or any(counters.get(key) != value for key, value in
                               [('total', '10'), ('executed', '10'), ('passed', '10'), ('failed', '0'), ('notExecuted', '0')]):
        raise ValueError('All ten original provider cases must execute and pass without skips.')
    outcomes = root.findall('.//{*}UnitTestResult')
    names = [x.get('testName') for x in outcomes]
    if len(names) != 10 or set(names) != expected_cases() or any(x.get('outcome') != 'Passed' for x in outcomes):
        raise ValueError('Exact original provider outcomes are missing, duplicated, substituted or not passed.')
    return {'cases': 10, 'passed': 10, 'skipped': 0, 'scope': 'all original SQL/PostgreSQL/Redis/MongoDB and replica-set cases'}


def redactions(environment):
    """Remove complete connection strings and common encoded/keyword password forms from native logs."""
    result = set()
    for name in REQUIRED:
        value = environment.get(name, '')
        if not value:
            continue
        result.add(value)
        for item in re.findall(r'(?i)(?:password|pwd)\s*=\s*([^;,]+)', value):
            result.add(item)
        if value.startswith('mongodb://'):
            password = urlsplit(value).password
            if password:
                result.update((password, unquote(password)))
    return sorted((x for x in result if x), key=len, reverse=True)


def sanitize(value, secrets):
    for secret in secrets:
        value = value.replace(secret, '[protected local provider credential]')
    return value


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--version')
    args = parser.parse_args()
    output = ROOT / 'artifacts/providers'
    output.mkdir(parents=True, exist_ok=True)
    receipt = output / 'summary.json'
    if receipt.exists():
        raise ValueError('Fresh provider evidence is required; retain prior evidence outside the checkout.')
    result = {'status': 'blocked', 'providersQualified': False, 'noExternalDatabase': True,
              'newBaseInfrastructure': False, 'credentialsDisplayed': False,
              'fixtureProvisionAndCleanupOwner': 'existing shared-local fixture harness'}
    environment = {k: v for k, v in os.environ.items() if k not in ('GH_TOKEN', 'GITHUB_TOKEN', 'NUGET_API_KEY', 'NPM_TOKEN', 'NODE_AUTH_TOKEN') and not k.endswith('_A2A_TOKEN')}
    secrets = redactions(environment)
    try:
        validate_environment(environment)
        resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
        with tempfile.TemporaryDirectory(prefix='pangolease-functional-', dir='/dev/shm') as temporary:
            command = ['dotnet', 'test', 'tests/PangoLease.FunctionalTests/PangoLease.FunctionalTests.csproj', '-c', 'Release',
                       '--no-build', '--no-restore', '--framework', 'net10.0', '-m:1', '-nr:false',
                       '--logger', 'trx;LogFileName=providers.trx', '--results-directory', temporary,
                       '-p:CollectCoverage=false', *version_arguments(args.version)]
            process = subprocess.run(command, cwd=ROOT, env=environment, capture_output=True, text=True, timeout=180)
            (output / 'providers.log').write_text(sanitize(process.stdout + '\n' + process.stderr, secrets))
            native = Path(temporary) / 'providers.trx'
            if native.exists():
                (output / 'providers.trx').write_text(sanitize(native.read_text(), secrets))
            process.check_returncode()
            result['functional'] = qualify_results(native)
        result.update(status='passed', providersQualified=True, rawTmpfsEvidenceRemoved=True)
    except ValueError as error:
        result['reason'] = sanitize(str(error), secrets)
    except Exception as error:
        result.update(errorType=type(error).__name__, sensitiveDetailsSuppressed=True)
    receipt.write_text(json.dumps(result, indent=2) + '\n')
    print(json.dumps(result))
    return 0 if result['providersQualified'] else 1


if __name__ == '__main__':
    raise SystemExit(main())
