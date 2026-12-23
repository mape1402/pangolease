"""Read-only PangoLease qualification. This script never publishes or grants release authority."""
import argparse
import hashlib
from decimal import Decimal
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
FRAMEWORKS = ('net8.0', 'net9.0', 'net10.0')
COVERAGE_POLICY = json.loads((ROOT / 'eng/package-inventory.json').read_text())['coverage']
MINIMUMS = {'lines': Decimal(str(COVERAGE_POLICY['lineMinimum'])),
            'branches': Decimal(str(COVERAGE_POLICY['branchMinimum']))}


def version_arguments(explicit=None, environment=None):
    """Apply one consistent verification version without editing stable source metadata."""
    environment = os.environ if environment is None else environment
    values = {value for value in [explicit, *(environment.get(name) for name in
              ('INTERNAL_VERSION', 'PUBLIC_VERSION', 'PACKAGE_VERSION'))] if value}
    if len(values) > 1:
        raise ValueError('Conflicting verification versions.')
    if not values:
        return []
    version = values.pop()
    if not re.fullmatch(r'(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?', version):
        raise ValueError('Invalid verification version.')
    return [f'-p:Version={version}', f'-p:PackageVersion={version}',
            f'-p:MinVerVersion={version}', f'-p:MinVerVersionOverride={version}',
            '-p:MinVerSkip=true', '-p:ContinuousIntegrationBuild=true']


def coverage_counts(path):
    """Fail closed on missing, malformed, empty or below-floor Cobertura evidence."""
    root = ET.parse(path).getroot()
    if root.tag != 'coverage':
        raise ValueError('Cobertura coverage root is required.')
    result = {}
    for kind in ('lines', 'branches'):
        covered = int(root.attrib[kind + '-covered'])
        total = int(root.attrib[kind + '-valid'])
        if total <= 0 or covered < 0 or covered > total:
            raise ValueError('Complete nonempty coverage counts are required.')
        percent = Decimal(covered) * 100 / Decimal(total)
        result[kind] = {'covered': covered, 'total': total, 'percent': str(percent)}
        if percent < MINIMUMS[kind]:
            raise ValueError(f'{kind} coverage {percent}% is below the reviewed baseline floor {MINIMUMS[kind]}%.')
    return result


def run(command, extra_environment=None):
    """Run fixed argv without passing publishing or agent credentials to source commands."""
    environment = dict(os.environ)
    for name in list(environment):
        if name in ('GH_TOKEN', 'GITHUB_TOKEN', 'NUGET_API_KEY') or name.endswith('_A2A_TOKEN'):
            environment.pop(name)
    environment.update(extra_environment or {})
    print('+ ' + ' '.join(command), flush=True)
    subprocess.run(command, cwd=ROOT, env=environment, check=True)


def select_coverage_report(paths):
    """Deduplicate identical collector/attachment copies; reject missing or conflicting datasets."""
    unique = {}
    for path in paths:
        unique.setdefault(hashlib.sha256(path.read_bytes()).hexdigest(), path)
    if len(unique) != 1:
        raise ValueError('Exactly one fresh unique consolidated Cobertura report is required.')
    return next(iter(unique.values()))


def validate_coverage_scope(path):
    """Require all six shipping assemblies; exclude samples and verifier fixtures."""
    root = ET.parse(path).getroot()
    names = [package.attrib.get('name') for package in root.findall('./packages/package')]
    expected = set(COVERAGE_POLICY['assemblies'])
    if len(names) != len(expected) or set(names) != expected:
        raise ValueError('Consolidated coverage must include exactly all evaluated library assemblies.')
    for package in root.findall('./packages/package'):
        if any(Decimal(package.attrib[kind + '-rate']) * 100 < MINIMUMS[key] for kind, key in (('line', 'lines'), ('branch', 'branches'))):
            raise ValueError('Every original module must retain100percent line and branch coverage.')


def test_units(version):
    """Retain100/100 on EACH original framework and original default threshold statistic."""
    report = ROOT / 'artifacts/coverage/coverage.cobertura.xml'
    raw = ROOT / 'artifacts/coverage/raw'
    if report.exists() or (raw.exists() and any(raw.iterdir())):
        raise ValueError('Fresh coverage evidence is required; retain previous evidence outside this checkout.')
    raw.mkdir(parents=True, exist_ok=True)
    results = ROOT / 'artifacts/test-results'
    temporary_root = ROOT / 'artifacts/test-tmp'
    temporary_root.mkdir(parents=True, exist_ok=True)
    by_framework = {}
    for framework in FRAMEWORKS:
        output = raw / framework
        output.mkdir()
        with tempfile.TemporaryDirectory(prefix='pangolease-vstest-', dir=temporary_root) as temporary:
            run(['dotnet', 'test', 'tests/PangoLease.Tests/PangoLease.Tests.csproj', '-c', 'Release',
                 '--no-build', '--no-restore', '--framework', framework, '-m:1', '-nr:false',
                 '--logger', 'trx;LogFileName=PangoLease.Tests-' + framework + '.trx', '--results-directory', str(results),
                 '-p:CollectCoverage=true', '-p:CoverletOutput=' + str(output) + '/',
                 '-p:CoverletOutputFormat=opencover%2ccobertura', '-p:Threshold=100',
                 '-p:ThresholdType=line%2cbranch', *version],
                {'VSTEST_ARTIFACTS_DIRECTORY': temporary, 'TMPDIR': temporary})
        selected = select_coverage_report(sorted(output.glob('coverage*.cobertura.xml')))
        validate_coverage_scope(selected)
        measured = coverage_counts(selected)
        by_framework[framework] = measured
        # The shared100percent gate reads this representative report only AFTER each framework passed.
        if framework == FRAMEWORKS[0]:
            shutil.copyfile(selected, report)
    (report.parent / 'summary.json').write_text(json.dumps(by_framework, indent=2) + '\n')
    with tempfile.TemporaryDirectory(prefix='pangolease-symbols-', dir=temporary_root) as temporary:
        run(['dotnet', 'test', 'tests/PangoLease.SymbolVerification.Tests/PangoLease.SymbolVerification.Tests.csproj',
             '-c', 'Release', '--no-build', '--no-restore', '--framework', 'net10.0', '-m:1', '-nr:false',
             '--logger', 'trx;LogFileName=PangoLease.SymbolVerification.Tests-net10.0.trx',
             '--results-directory', str(results), *version], {'VSTEST_ARTIFACTS_DIRECTORY': temporary})
    print(json.dumps({'coverageByFramework': by_framework}), flush=True)


def test(version):
    """Run the original functional suite with its native fixture-dependent skips."""
    test_units(version)
    run(['dotnet', 'test', 'tests/PangoLease.FunctionalTests/PangoLease.FunctionalTests.csproj',
         '-c', 'Release', '--no-build', '--no-restore', '--framework', 'net10.0',
         '-m:1', '-nr:false', '--verbosity', 'normal', *version])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stage', choices=['restore', 'build', 'test', 'test-units', 'analyzers'])
    parser.add_argument('--version', help='Verification-only override; never a publication authorization.')
    args = parser.parse_args()
    version = version_arguments(args.version)
    if args.stage == 'restore':
        run(['dotnet', 'restore', 'PangoLease.sln', '-p:NuGetAudit=true', '-p:NuGetAuditMode=all',
             '-p:NuGetAuditLevel=low', '-p:TreatWarningsAsErrors=true', '-m:1', '-nr:false', *version])
    elif args.stage == 'build':
        run(['dotnet', 'build', 'PangoLease.sln', '-c', 'Release', '--no-restore', '-m:1', '-nr:false', *version])
    elif args.stage == 'analyzers':
        run(['dotnet', 'build', 'PangoLease.sln', '-c', 'Release', '--no-restore', '-m:1', '-nr:false',
             '--no-incremental', '-p:RunAnalyzers=true', '-p:RunAnalyzersDuringBuild=true', '-p:TreatWarningsAsErrors=true', *version])
    elif args.stage == 'test-units':
        test_units(version)
    else:
        test(version)


if __name__ == '__main__':
    main()
