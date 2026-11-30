"""CI 门禁的 Python 路径与模块解析。"""
from __future__ import annotations

import ast
import posixpath
from typing import Dict, Iterable, List, Optional, Set, Tuple

from .config import PATH_TYPES, ToolError
from .repository import Repository, repository_path


def dotted(node: ast.AST) -> Optional[str]:
    parts: List[str] = []
    while isinstance(node, ast.Attribute):
        parts.append(node.attr)
        node = node.value
    if not isinstance(node, ast.Name):
        return None
    return ".".join([node.id, *reversed(parts)])


def literal(node: ast.AST) -> Optional[Tuple[str, bool]]:
    """字符串常量 (值, True)；f-string 取第一个插值之前的常量前缀 (前缀, 是否没有插值)。"""
    if isinstance(node, ast.Constant) and isinstance(node.value, str):
        return node.value, True
    if isinstance(node, ast.JoinedStr):
        prefix = ""
        for value in node.values:
            if not (isinstance(value, ast.Constant) and isinstance(value.value, str)):
                return prefix, False
            prefix += value.value
        return prefix, True
    return None


def parent(base: Optional[Tuple[str, bool]]) -> Optional[Tuple[str, bool]]:
    if base is None or not base[1] or not base[0]:
        return None  # 前缀的上级不可知；仓库根之上不在仓库里
    return posixpath.dirname(base[0]), True


def join(base: Optional[Tuple[str, bool]], parts: Iterable[ast.AST]) -> Optional[Tuple[str, bool]]:
    """在仓库路径后拼路径段：常量段照拼，f-string 只拼常量前缀，其他表达式只留目录前缀。"""
    if base is None:
        return None
    path, complete = base
    for part in parts:
        if not complete:
            break
        value = literal(part)
        if value is None:
            return (path + "/" if path else ""), False
        resolved = repository_path(f"{path}/{value[0]}" if path else value[0], value[1])
        if resolved is None or resolved[1]:
            return None  # 绝对路径，或爬出了仓库
        path, complete = resolved[0], value[1]
    return path, complete


def local_names(function: ast.AST) -> Set[str]:
    """函数的形参与函数体里赋值的名字（global / nonlocal 声明的除外）：它们遮住同名的模块级名字。"""
    arguments = function.args  # type: ignore[attr-defined]
    names = {argument.arg for argument in [*arguments.posonlyargs, *arguments.args, *arguments.kwonlyargs,
                                           arguments.vararg, arguments.kwarg] if argument}
    declared: Set[str] = set()
    body = function.body if isinstance(function.body, list) else [function.body]  # type: ignore[attr-defined]
    for node in (inner for statement in body for inner in ast.walk(statement)):
        if isinstance(node, ast.Name) and isinstance(node.ctx, ast.Store):
            names.add(node.id)
        elif isinstance(node, (ast.Global, ast.Nonlocal)):
            declared.update(node.names)
    return names - declared


class PythonSource:
    """工作流运行的一个 Python 文件。

    路径以仓库根为锚才算读仓库：__file__ 推出的路径（Path(__file__).resolve().parents[1] 等）、模块顶层赋给名字的这类路径
    （如 ROOT、SCRIPT），以及传给 Path()、os.path.join()、open() 的相对路径字符串（dotnet 区域的作业在本目录运行它们）；在锚上用 /、joinpath、
    os.path.join 拼常量段，f-string 取常量前缀。临时目录这类别的锚上拼出的路径不算。"""

    def __init__(self, path: str, text: str, cwd: str = "") -> None:
        self.path = path
        self.cwd = cwd
        self.imports: Dict[str, Tuple[str, Optional[str]]] = {}
        try:
            self.tree = ast.parse(text, filename=path)
        except SyntaxError as error:
            raise ToolError(f"{path} 不是合法的 Python：{error}") from error
        self.names: Dict[str, Tuple[str, bool]] = {}  # 模块顶层赋了仓库路径的名字
        self.definitions: Set[int] = set()  # 这些赋值本身不算引用，用到名字的地方才算
        for node in self.tree.body:
            targets = node.targets if isinstance(node, ast.Assign) else [node.target] if isinstance(node, ast.AnnAssign) else []
            if not targets or not all(isinstance(target, ast.Name) for target in targets) or node.value is None:
                continue
            value = self.value(node.value, self.names)
            for target in targets:
                if value is None:
                    self.names.pop(target.id, None)  # type: ignore[attr-defined]
                else:
                    self.names[target.id] = value  # type: ignore[attr-defined]
                    self.definitions.add(id(node))

    def value(self, node: ast.AST, names: Dict[str, Tuple[str, bool]]) -> Optional[Tuple[str, bool]]:
        """node 求出的仓库相对路径 (路径, 是否完整)；不是以仓库根为锚的路径时返回 None。"""
        if isinstance(node, ast.Name):
            return (self.path, True) if node.id == "__file__" else names.get(node.id)
        if isinstance(node, ast.Attribute) and dotted(node) in names:
            return names[dotted(node)]  # type: ignore[index]
        if isinstance(node, ast.Attribute) and node.attr == "parent":
            return parent(self.value(node.value, names))
        if isinstance(node, ast.Subscript) and isinstance(node.value, ast.Attribute) and node.value.attr == "parents":
            base, index = self.value(node.value.value, names), node.slice
            if not (isinstance(index, ast.Constant) and isinstance(index.value, int)):
                return None
            for _ in range(index.value + 1):
                base = parent(base)
            return base
        if isinstance(node, ast.BinOp) and isinstance(node.op, ast.Div):
            return join(self.value(node.left, names), [node.right])
        if not isinstance(node, ast.Call):
            return None
        name, args = dotted(node.func) or "", node.args
        if name in ("Path.cwd", "pathlib.Path.cwd", "os.getcwd"):
            return self.cwd, True
        if name in ("str", "os.fspath", "os.path.abspath", "os.path.realpath", "os.path.normpath") and args:
            return self.value(args[0], names)
        if name == "os.path.dirname" and args:
            return parent(self.value(args[0], names))
        if name == "os.path.join" or name.split(".")[-1] in PATH_TYPES:
            base = self.value(args[0], names) if args else None
            if base is not None:
                return join(base, args[1:])
            return join((self.cwd, True), args) if args and literal(args[0]) else None
        if isinstance(node.func, ast.Attribute):
            base = self.value(node.func.value, names)
            if node.func.attr in ("resolve", "absolute", "expanduser"):
                return base
            if node.func.attr == "joinpath":
                return join(base, args)
        return None

    def references(self, rebound: Iterable[str] = ()) -> List[Tuple[int, str, bool]]:
        """(行号, 仓库相对路径, 是否完整)。rebound 是加载本模块的测试会换掉的模块级名字：函数里用到它们时不算以仓库根为锚。"""
        found: List[Tuple[int, str, bool]] = []
        replaced = set(rebound)

        def visit(node: ast.AST, names: Dict[str, Tuple[str, bool]]) -> None:
            if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef, ast.Lambda)):
                outer = [*getattr(node, "decorator_list", []), *node.args.defaults, *node.args.kw_defaults]
                for item in outer:
                    if item is not None:
                        visit(item, names)
                hidden = local_names(node) | replaced
                inner = {name: value for name, value in names.items() if name.split(".", 1)[0] not in hidden}
                for child in node.body if isinstance(node.body, list) else [node.body]:
                    visit(child, inner)
                return
            if isinstance(node, ast.expr):
                value = self.value(node, names)
                if value is None and isinstance(node, ast.Call) and dotted(node.func) in ("open", "io.open") and node.args:
                    first = node.args[0]
                    value = self.value(first, names) or (join((self.cwd, True), [first]) if literal(first) else None)
                if value is not None:
                    if value[0]:
                        found.append((node.lineno, *value))
                    return
            for child in ast.iter_child_nodes(node):
                visit(child, names)

        for statement in self.tree.body:
            if id(statement) not in self.definitions:
                visit(statement, self.names)
        return found

    def rebound(self, alias: str) -> Set[str]:
        """本文件给 alias 模块换掉的模块级名字：alias.X = …（含解包赋值）、setattr(alias, "X", …)、patch.object(alias, "X", …)。"""
        found: Set[str] = set()
        for node in ast.walk(self.tree):
            targets = node.targets if isinstance(node, ast.Assign) else [node.target] if isinstance(node, (ast.AugAssign, ast.AnnAssign)) else []
            pending = list(targets)
            while pending:
                target = pending.pop()
                if isinstance(target, (ast.Tuple, ast.List)):
                    pending.extend(target.elts)
                elif isinstance(target, ast.Starred):
                    pending.append(target.value)
                elif isinstance(target, ast.Attribute) and isinstance(target.value, ast.Name) and target.value.id == alias:
                    found.add(target.attr)
            if isinstance(node, ast.Call) and (dotted(node.func) or "").split(".")[-1] in ("setattr", "object") and len(node.args) >= 2:
                module, name = node.args[:2]
                if isinstance(module, ast.Name) and module.id == alias and literal(name) and literal(name)[1]:  # type: ignore[index]
                    found.add(literal(name)[0])  # type: ignore[index]
        return found

    def loads(self, repository: Repository) -> List[Tuple[str, Optional[str]]]:
        """本文件导入、按路径加载或引用到的本仓库 .py 文件：(路径, 模块在本文件里的名字)。from 导入、当脚本运行等
        拿不到模块对象的方式，名字为 None。"""
        directories = [posixpath.dirname(self.path)]
        for node in ast.walk(self.tree):
            if isinstance(node, ast.Call) and dotted(node.func) in ("sys.path.insert", "sys.path.append") and node.args:
                value = self.value(node.args[-1], self.names)
                if value and value[1]:
                    directories.append(value[0])

        def module(name: str, level: int = 0) -> Optional[str]:
            roots = directories
            if level:
                directory = posixpath.dirname(self.path)
                for _ in range(level - 1):
                    directory = posixpath.dirname(directory)
                roots = [directory]
            for root in roots:
                stem = posixpath.join(root, *name.split(".")) if name else root
                for candidate in (stem + ".py", posixpath.join(stem, "__init__.py")):
                    if candidate in repository.names:
                        return candidate
            return None

        found: List[Tuple[str, Optional[str]]] = []
        calls: Dict[int, str] = {}  # spec_from_file_location 调用 → 加载的文件
        by_path: Set[Tuple[int, str]] = set()  # 交给 spec_from_file_location 的路径按加载处理，不再当脚本引用
        for node in ast.walk(self.tree):
            if isinstance(node, ast.Import):
                for item in node.names:
                    target = module(item.name)
                    if target:
                        alias = item.asname or item.name
                        self.imports[alias] = (target, None)
                        found.append((target, alias))
            elif isinstance(node, ast.ImportFrom):
                name = node.module or ""
                origin = module(name, node.level)
                if origin:
                    found.append((origin, None))
                for item in node.names:
                    alias = item.asname or item.name
                    target = module(".".join(filter(None, (name, item.name))), node.level)
                    if target:
                        self.imports[alias] = (target, None)
                        found.append((target, alias))
                    elif origin:
                        self.imports[alias] = (origin, item.name)
            elif isinstance(node, ast.Call) and (dotted(node.func) or "").endswith("spec_from_file_location") and len(node.args) >= 2:
                value = self.value(node.args[1], self.names)
                if value and value[1] and value[0] in repository.names:
                    calls[id(node)] = value[0]
                    by_path.add((node.args[1].lineno, value[0]))
        specs: Dict[str, int] = {}
        named: Set[int] = set()
        for node in self.tree.body:  # 模块顶层的 spec = spec_from_file_location(…)；alias = module_from_spec(spec)
            if not (isinstance(node, ast.Assign) and len(node.targets) == 1 and isinstance(node.targets[0], ast.Name)
                    and isinstance(node.value, ast.Call)):
                continue
            target, argument = node.targets[0].id, node.value.args[0] if node.value.args else None
            if id(node.value) in calls:
                specs[target] = id(node.value)
            elif (dotted(node.value.func) or "").endswith("module_from_spec") and isinstance(argument, ast.Name) and argument.id in specs:
                named.add(specs[argument.id])
                found.append((calls[specs[argument.id]], target))
        found += [(path, None) for call, path in calls.items() if call not in named]
        found += [(path, None) for line, path, complete in self.references()
                  if complete and path.endswith(".py") and path in repository.names and path != self.path and (line, path) not in by_path]
        return found
