#!/usr/bin/env python3
"""校验 Xcode project.pbxproj 的基本结构完整性（括号配平 + 关键段落存在）。

用途：在 Codemagic 云构建归档前快速自检手写/生成的 pbxproj，
      避免结构损坏导致 xcodebuild 报难以定位的错误。
用法：python3 scripts/check_xcodeproj.py <path/to/project.pbxproj>
"""
import sys


def main() -> int:
    if len(sys.argv) < 2:
        print("用法: check_xcodeproj.py <project.pbxproj>")
        return 2
    path = sys.argv[1]
    try:
        text = open(path, encoding="utf-8").read()
    except OSError as e:
        print(f"无法读取 {path}: {e}")
        return 2

    errors = []
    # 1. 括号配平
    if text.count("{") != text.count("}"):
        errors.append(f"大括号不配平: {{={text.count('{')} }}={text.count('}')}")
    if text.count("(") != text.count(")"):
        errors.append(f"小括号不配平: (={text.count('(')} )={text.count(')')}")

    # 2. 关键段落存在
    required = [
        "PBXBuildFile",
        "PBXFileReference",
        "PBXGroup",
        "PBXNativeTarget",
        "PBXProject",
        "PBXSourcesBuildPhase",
        "PBXFrameworksBuildPhase",
        "XCBuildConfiguration",
        "XCConfigurationList",
        "End PBXProject section",
    ]
    for section in required:
        if section not in text:
            errors.append(f"缺少关键段落: {section}")

    # 3. 签名相关设置（开发包需要自动签名）
    if "CODE_SIGN_STYLE" not in text and "CODE_SIGN_IDENTITY" not in text:
        errors.append("未找到任何签名设置(CODE_SIGN_STYLE/CODE_SIGN_IDENTITY)，归档可能失败")

    if errors:
        print(f"[FAIL] {path} 校验未通过:")
        for e in errors:
            print(f"  - {e}")
        return 1

    print(f"[OK] {path} 结构校验通过 "
          f"({{={text.count('{')} }}={text.count('}')}, "
          f"行数={text.count(chr(10))})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
