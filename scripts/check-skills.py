#!/usr/bin/env python3
"""Checks the skills against the packages that the validstate-app template pins.

1. Compiles every ```fsharp block, and every API name in backticks such as `Flow.race`.
2. Compares the AXG table with the rules inside the pinned Axial.Guardrails package.
3. Runs scripts/skill-examples/Checks.fs, which uses the examples about stopping and cleanup.
4. Compares the versions on each "Checked against" line with the pinned ones.

A block that cannot stand alone is marked ```fsharp fragment. It is counted, not compiled. The blocks of one document
are compiled in order, after scripts/skill-examples/<skill>.fs, which declares the types they take for granted.
Names under a heading "Upgrading" are not checked: that section lists what is gone.
"""

import argparse
import os
import pathlib
import re
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
PINS = ROOT / "templates/content/validstate-app/Directory.Packages.props"

# What the examples use. A package the template does not pin has its version here; None means the pinned one.
PACKAGES = {
    "FSharp.Core": None,
    "Axial": None,
    "Axial.FileSystem": None,
    "Axial.Configuration": None,
    "Axial.ElmishFlows": None,
    "Axial.Guardrails": None,
    "Axial.Process": "Axial",
    "Axial.Console": "Axial",
    "Axial.HttpClient": "Axial",
    "Axial.Network": "Axial",
    "Reified.Schema": None,
    "Reified.Schema.Testing": "Reified.Schema",
    "Elmish": None,
    "Elmish.Avalonia.Glue": None,
    "Elmish.Avalonia.Glue.Projection": None,
    "Avalonia": None,
}

# Modules whose members are checked where the prose names them.
MODULES = """
    App Archives Cache Cause Clock Config ConfigError ConfigSource Console Cmd.OfFlow Cmd.OfFlow.Latest Data Deferred
    Dequeue ElmishRuntime Exit Fiber FileSystem Files Flow FlowStream Framing Guid Hub Inspect Json Layer Log Network Never
    Parallelism Process Queue Random Ref Refinement Resource RunOn Schema SchemaErrors SchemaGen Semaphore
    Sub.OfFlowStream SubscriptionRef TestClock TestPlatform TimeZone UnionCase Violation Constraint
""".split()

# Where the prose names a .NET member, or one the reader writes.
NOT_AXIAL = {"Guid.NewGuid", "Archives.service", "Console.WriteLine", "Process.Start"}

OPENS = """open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks
"""


def pins():
    text = PINS.read_text()
    variables = dict(re.findall(r"<(\w+Version)>([^<]+)</", text))
    found = re.findall(r'<PackageVersion Include="([^"]+)" Version="([^"]+)"', text)
    return {name: re.sub(r"\$\((\w+)\)", lambda m: variables[m[1]], version) for name, version in found}


def blocks(text):
    """Every fenced F# block as (line of its first code line, is it a fragment, code)."""
    pattern = re.compile(r"^([ ]*)```fsharp([^\n]*)\n(.*?)^\1```", re.M | re.S)
    for match in pattern.finditer(text):
        indent = match[1]
        lines = [line.removeprefix(indent) for line in match[3].splitlines()]
        yield text.count("\n", 0, match.start(3)) + 1, "fragment" in match[2].split(), lines


def names(text):
    """API names in the prose, each with its line."""
    prose = re.sub(r"^[ ]*```.*?^[ ]*```", lambda m: "\n" * m[0].count("\n"), text, flags=re.M | re.S)
    heads = "|".join(sorted(map(re.escape, MODULES), key=len, reverse=True))
    skipping = False
    for number, line in enumerate(prose.splitlines(), 1):
        if line.startswith("#"):
            skipping = "Upgrading" in line
        if skipping:
            continue
        for code in re.findall(r"`([^`]+)`", line):
            for head, member in re.findall(rf"(?<![\w.])({heads})\.(\w+)", code):
                name = f"{head}.{member}"
                if name not in NOT_AXIAL:
                    yield number, name
            interface = re.fullmatch(r"(?:'\w+ :> )?(I[A-Z][a-z]\w+)", code)
            if interface:
                yield number, interface[1]


def source(document, skill):
    """One F# file for a document. #line makes compiler errors point into the document."""
    prelude = ROOT / f"scripts/skill-examples/{skill}.fs"
    text = document.read_text()
    module = re.sub(r"\W", "_", f"{skill}_{document.stem}")
    out = [f"module Skills.{module}", OPENS]
    if prelude.exists():
        out += [f'#line 1 "{prelude}"', prelude.read_text()]
    compiled = fragments = 0
    for line, fragment, code in blocks(text):
        if fragment:
            fragments += 1
            continue
        compiled += 1
        out += ["[<AutoOpen>]", f"module Block{line} =", f'#line {line} "{document}"']
        out += ["    " + each if each else "" for each in code]
    seen = {}
    for line, name in names(text):
        seen.setdefault(name, line)
    if seen:
        out += ["module Names ="]
        out += [f'#line {line} "{document}"\n    let _ = nameof {name}' for name, line in seen.items()]
    return module, "\n".join(out) + "\n", compiled, fragments, len(seen)


def project(versions, files):
    references = "\n".join(
        f'    <PackageReference Include="{name}" Version="{versions[version or name] if (version or name) in versions else version}"'
        + (' PrivateAssets="all" />' if name == "Axial.Guardrails" else " />")
        for name, version in PACKAGES.items()
    )
    compile_items = "\n".join(f'    <Compile Include="{file}" />' for file in files)
    compile_items += f'\n    <Compile Include="{ROOT / "scripts/skill-examples/Checks.fs"}" AxialCapability="console" />'
    return f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <DisableImplicitFSharpCoreReference>true</DisableImplicitFSharpCoreReference>
    <!-- 64: the examples are written for a reader, who does not see annotations. 3370, 1182: style only. -->
    <NoWarn>$(NoWarn);64;3370;1182</NoWarn>
    <AxialGuardrailsMode>Full</AxialGuardrailsMode>
  </PropertyGroup>
  <ItemGroup>
{compile_items}
  </ItemGroup>
  <ItemGroup>
{references}
  </ItemGroup>
</Project>
"""


def catalogue(program, version):
    """The rules as the pinned analyzer lists them (Axial.Guardrails.RuleNames.all)."""
    cache = pathlib.Path(os.environ.get("NUGET_PACKAGES", pathlib.Path.home() / ".nuget/packages"))
    library = cache / f"axial.guardrails/{version}/analyzers/Axial.Guardrails.Analyzers.dll"
    listed = subprocess.run(["dotnet", str(program), "--rules", str(library)], stdout=subprocess.PIPE, text=True, check=True)
    return dict(line.split() for line in listed.stdout.splitlines())


def check_table(rules, version):
    table = ROOT / "skills/validstate-axial/guardrails.md"
    documented = dict(re.findall(r"^\| (AXG\d{3}) \| `([a-z-]+)` \|", table.read_text(), re.M))
    problems = []
    for code in sorted(rules.keys() | documented.keys()):
        if rules.get(code) != documented.get(code):
            problems.append(f"{table}: {code} is {documented.get(code)} here and {rules.get(code)} in Axial.Guardrails {version}")
    last = max(rules)
    for document in documents() + [ROOT / "README.md"]:
        for first, final in re.findall(r"(AXG\d{3})-(AXG\d{3})", document.read_text()):
            if (first, final) != (min(rules), last):
                problems.append(f"{document}: says {first}-{final}; the rules are {min(rules)}-{last}")
    return problems


def check_versions(versions):
    problems = []
    for document in documents():
        line = re.search(r"^Checked against .*$", document.read_text(), re.M)
        if not line:
            problems.append(f'{document}: has no "Checked against" line')
            continue
        for name, version in re.findall(r"([\w.]+) (?:and its \w+ package )?(\d+\.\d+\.\d+)", line[0]):
            if name in versions and versions[name] != version:
                problems.append(f"{document}: checked against {name} {version}, but the template pins {versions[name]}")
    return problems


def documents():
    return sorted((ROOT / "skills").glob("*/*.md"))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--work", help="folder for the generated project (default: a temporary one)")
    options = parser.parse_args()
    versions = pins()
    problems = check_versions(versions)

    with tempfile.TemporaryDirectory() as temporary:
        work = pathlib.Path(options.work or temporary).resolve()
        work.mkdir(parents=True, exist_ok=True)
        files = []
        for document in documents():
            module, text, compiled, fragments, checked = source(document, document.parent.name)
            (work / f"{module}.fs").write_text(text)
            files.append(f"{module}.fs")
            print(f"{document.relative_to(ROOT)}: {compiled} blocks compiled, {fragments} fragments skipped, {checked} names")
        (work / "SkillExamples.fsproj").write_text(project(versions, files))
        built = subprocess.run(
            ["dotnet", "build", str(work / "SkillExamples.fsproj"), "--nologo", "-v", "quiet", "-m:1", "-clp:NoSummary"],
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, cwd=work,
        )
        if built.returncode != 0:
            errors = sorted({re.sub(r" \[[^\]]*\]$", "", line) for line in built.stdout.splitlines() if " error " in line})
            problems += errors or [built.stdout]
        else:
            program = work / "bin/Debug/net10.0/SkillExamples.dll"
            problems += check_table(catalogue(program, versions["Axial.Guardrails"]), versions["Axial.Guardrails"])
            ran = subprocess.run(["dotnet", str(program)], stdout=subprocess.PIPE,
                                 stderr=subprocess.STDOUT, text=True, timeout=120)
            print(ran.stdout, end="")
            if ran.returncode != 0:
                problems.append("The examples do not behave as the skill says (see above)")

    for problem in problems:
        print(problem, file=sys.stderr)
    print(f"{len(problems)} problem(s)" if problems else "The skills agree with the pinned packages.")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
