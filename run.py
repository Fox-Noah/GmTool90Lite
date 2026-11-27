#!/usr/bin/env python3
"""构建并启动 GmTool90Lite 桌面工具。"""

import argparse
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
PROJECT = ROOT / "GmTool90Lite.csproj"


def main() -> int:
    parser = argparse.ArgumentParser(description="构建并启动 GmTool90Lite")
    parser.add_argument("--no-build", action="store_true", help="跳过构建，直接运行已有 exe")
    parser.add_argument("--debug", action="store_true", help="使用 Debug 配置（默认 Release）")
    parser.add_argument("app_args", nargs=argparse.REMAINDER, help="透传给 GmTool90Lite 的参数")
    opts = parser.parse_args()

    config = "Debug" if opts.debug else "Release"
    exe = ROOT / "bin" / config / "net9.0-windows" / "GmTool90Lite.exe"

    if not opts.no_build:
        result = subprocess.run(
            ["dotnet", "build", str(PROJECT), "-c", config],
            cwd=str(ROOT),
        )
        if result.returncode != 0:
            print(f"构建失败（退出码 {result.returncode}），未启动程序。", file=sys.stderr)
            return result.returncode

    if not exe.is_file():
        print(f"找不到可执行文件：{exe}", file=sys.stderr)
        return 1

    return subprocess.run([str(exe), *opts.app_args], cwd=str(exe.parent)).returncode


if __name__ == "__main__":
    sys.exit(main())
