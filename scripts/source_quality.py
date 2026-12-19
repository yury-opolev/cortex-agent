"""Offline Python source limits; shared implementation with the speech sidecars."""
import argparse
import ast
import hashlib
import io
import json
import os
from pathlib import Path, PurePosixPath
import subprocess
import sys
import tokenize

SCOPES = (ast.ClassDef, ast.FunctionDef, ast.AsyncFunctionDef, ast.Lambda)
SIMPLE_DECISIONS = {
    ast.If: 1, ast.IfExp: 1, ast.For: 1, ast.AsyncFor: 1,
    ast.While: 1, ast.ExceptHandler: 1, ast.Assert: 1,
}
EXCLUDED = {".git", ".worktrees", ".venv", "venv", "__pycache__",
            ".pytest_cache", "models", "artifacts", "bin", "obj"}
BASELINE = "quality/python-baseline.json"


class Decisions(ast.NodeVisitor):
    def __init__(self, root):
        self.root = root
        self.value = 1

    def visit(self, node):
        if node is not self.root and isinstance(node, SCOPES):
            return
        self.value += SIMPLE_DECISIONS.get(type(node), 0)
        if isinstance(node, ast.BoolOp):
            self.value += len(node.values) - 1
        elif isinstance(node, ast.comprehension):
            self.value += 1 + len(node.ifs)
        elif isinstance(node, ast.MatchOr):
            self.value += len(node.patterns) - 1
        elif isinstance(node, ast.match_case):
            wildcard = isinstance(node.pattern, ast.MatchAs) and node.pattern.pattern is None
            self.value += int(not wildcard) + int(node.guard is not None)
        super().visit(node)


def docstring_starts(tree):
    docs = set()
    for node in ast.walk(tree):
        if not isinstance(node, (ast.Module, ast.ClassDef, ast.FunctionDef, ast.AsyncFunctionDef)):
            continue
        body = node.body
        if body and isinstance(body[0], ast.Expr):
            value = body[0].value
            if isinstance(value, ast.Constant) and isinstance(value.value, str):
                docs.add((value.lineno, value.col_offset))
    return docs


def code_lines(source, tree):
    docs = docstring_starts(tree)
    ignored = {tokenize.COMMENT, tokenize.NL, tokenize.NEWLINE, tokenize.INDENT,
               tokenize.DEDENT, tokenize.ENDMARKER, tokenize.ENCODING}
    lines = set()
    text = source.splitlines()
    for token in tokenize.generate_tokens(io.StringIO(source).readline):
        if token.type in ignored or token.start in docs:
            continue
        lines.update(line for line in range(token.start[0], token.end[0] + 1)
                     if line <= len(text) and text[line - 1].strip())
    return lines


def parameter_count(node, in_class):
    args = node.args
    positional = args.posonlyargs + args.args
    count = len(positional) + len(args.kwonlyargs) + int(args.vararg is not None) + int(args.kwarg is not None)
    decorators = getattr(node, "decorator_list", [])
    is_static = any(getattr(d, "id", getattr(d, "attr", "")) == "staticmethod" for d in decorators)
    if in_class and positional and positional[0].arg in ("self", "cls") and not is_static:
        count -= 1
    return count


class Metrics(ast.NodeVisitor):
    def __init__(self, source, file, tree):
        self.file = file
        self.lines = code_lines(source, tree)
        self.stack = []
        self.items = []

    def record(self, node, kind):
        name = getattr(node, "name", None)
        if name is None:
            digest = hashlib.sha256(ast.dump(node).encode()).hexdigest()[:16]
            name = f"lambda-{digest}"
        symbol = f"{self.file}:{'.'.join([n for n, _ in self.stack] + [name])}"
        first = min([node.lineno] + [d.lineno for d in getattr(node, "decorator_list", [])])
        item = dict(symbol=symbol, file=self.file, line=first, kind=kind,
                    test=PurePosixPath(self.file).parts[0] == "tests",
                    lines=sum(first <= line <= node.end_lineno for line in self.lines),
                    complexity=0, parameters=0)
        if kind == "function":
            decision = Decisions(node)
            decision.visit(node)
            item["complexity"] = decision.value
            item["parameters"] = parameter_count(node, bool(self.stack and self.stack[-1][1] == "class"))
        self.items.append(item)
        self.stack.append((name, kind))
        self.generic_visit(node)
        self.stack.pop()

    def visit_ClassDef(self, node):
        self.record(node, "class")

    def visit_FunctionDef(self, node):
        self.record(node, "function")

    visit_AsyncFunctionDef = visit_FunctionDef
    visit_Lambda = visit_FunctionDef


def measure(source, file):
    tree = ast.parse(source, filename=file)
    metrics = Metrics(source, file, tree)
    metrics.visit(tree)
    return metrics.items


def findings(items):
    result = []
    for item in items:
        multiplier = 2 if item["test"] else 1
        limits = {"complexity": 15, "function-lines": 80 * multiplier, "parameters": 6 * multiplier}
        values = {"complexity": item["complexity"], "function-lines": item["lines"],
                  "parameters": item["parameters"]}
        if item["kind"] == "class":
            limits, values = {"class-lines": 500 * multiplier}, {"class-lines": item["lines"]}
        for metric, limit in limits.items():
            if values[metric] > limit:
                result.append(dict(item, metric=metric, value=values[metric], limit=limit,
                                   key=f"{metric}:{item['symbol']}"))
    return result


def check_allowances(current, original):
    return [f"New/increased allowance: {key} = {value} (allowed {original.get(key, 0)})"
            for key, value in current.items() if value > original.get(key, 0)]


def allowances(violations):
    result = {}
    for finding in violations:
        key = finding["key"]
        result[key] = max(result.get(key, 0), finding["value"])
    return result


def reject_duplicates(pairs):
    result = {}
    for key, value in pairs:
        if key in result or type(value) is not int or value <= 0:
            raise ValueError(f"Invalid/duplicate baseline entry: {key}")
        result[key] = value
    return result


def read_baseline(text):
    result = json.loads(text, object_pairs_hook=reject_duplicates)
    if not isinstance(result, dict):
        raise ValueError("Baseline must be a JSON object")
    return result


def git(root, *args):
    return subprocess.run(["git", *args], cwd=root, capture_output=True,
                          text=True, check=True, timeout=30).stdout


def guard_baseline(root, base, current, actual):
    if not base:
        return []
    git(root, "rev-parse", "--verify", f"{base}^{{commit}}")
    exists = git(root, "ls-tree", "--name-only", base, "--", BASELINE).strip()
    previous = read_baseline(git(root, "show", f"{base}:{BASELINE}")) if exists else actual
    return check_allowances(current, previous)


def raise_walk_error(error):
    raise error


def source_files(root):
    for folder, directories, files in os.walk(root, onerror=raise_walk_error):
        directories[:] = sorted(d for d in directories if d not in EXCLUDED
                                and not (Path(folder) / d / ".git").exists())
        for name in directories + files:
            if (Path(folder) / name).is_symlink():
                raise ValueError(f"Refusing source-tree symlink: {Path(folder) / name}")
        for name in sorted(files):
            if name.endswith(".py"):
                yield Path(folder) / name


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def run(options):
    root = Path(options.root).resolve()
    items = [item for path in source_files(root)
             for item in measure(path.read_text(encoding="utf-8-sig"), path.relative_to(root).as_posix())]
    violations = findings(items)
    actual = allowances(violations)
    path = root / BASELINE
    if options.command == "create-baseline":
        if path.exists():
            raise ValueError("Baseline already exists; use ratchet.")
        write_json(path, actual)
    baseline = read_baseline(path.read_text(encoding="utf-8"))
    errors = check_allowances(actual, baseline)
    if options.command in ("check", "report"):
        errors += [f"Stale baseline; run ratchet: {error}"
                   for error in check_allowances(baseline, actual)]
    errors += guard_baseline(root, options.base, baseline, actual)
    if options.command == "ratchet" and not errors:
        write_json(path, actual)
    if options.report:
        write_json(Path(options.report), dict(symbols=items, findings=violations))
    print(f"Source quality: {len(items)} symbols, {len(violations)} legacy/current violations, {len(errors)} errors.")
    for error in errors:
        print(error, file=sys.stderr)
    if options.command == "report":
        for finding in sorted(violations, key=lambda f: f["value"] / f["limit"], reverse=True)[:20]:
            print(f"{finding['file']}:{finding['line']} {finding['metric']}={finding['value']}/{finding['limit']}")
    return int(bool(errors))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("check", "report", "create-baseline", "ratchet"))
    parser.add_argument("--root", default=Path(__file__).resolve().parents[1])
    parser.add_argument("--base")
    parser.add_argument("--report")
    options = parser.parse_args()
    try:
        return run(options)
    except (OSError, ValueError, SyntaxError, tokenize.TokenError,
            subprocess.SubprocessError) as error:
        print(f"Source quality failed: {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
