#!/usr/bin/env python3
"""生成 iDisplayReceiver.xcodeproj/project.pbxproj（Xcode 兼容的纯文本工程文件）。
在任意平台运行均可；生成后用 Xcode 打开即可编译打包 .ipa。"""
import os, uuid

def oid():
    return uuid.uuid4().hex[:24].upper()

# 源文件
M = [
    ("main.m", "sourcecode.c.objc"),
    ("AppDelegate.m", "sourcecode.c.objc"),
    ("IDProtocol.m", "sourcecode.c.objc"),
    ("IDDiscovery.m", "sourcecode.c.objc"),
    ("IDStreamClient.m", "sourcecode.c.objc"),
    ("IDUsbListener.m", "sourcecode.c.objc"),
    ("IDAudioPlayer.m", "sourcecode.c.objc"),
    ("IDH264Decoder.m", "sourcecode.c.objc"),
    ("IDVideoView.m", "sourcecode.c.objc"),
    ("IDDevicesViewController.m", "sourcecode.c.objc"),
    ("IDViewerViewController.m", "sourcecode.c.objc"),
    ("IDSettings.m", "sourcecode.c.objc"),
    ("IDSettingsViewController.m", "sourcecode.c.objc"),
]
H = [
    ("AppDelegate.h", "sourcecode.c.h"),
    ("IDProtocol.h", "sourcecode.c.h"),
    ("IDDiscovery.h", "sourcecode.c.h"),
    ("IDStreamClient.h", "sourcecode.c.h"),
    ("IDUsbListener.h", "sourcecode.c.h"),
    ("IDAudioPlayer.h", "sourcecode.c.h"),
    ("IDH264Decoder.h", "sourcecode.c.h"),
    ("IDVideoView.h", "sourcecode.c.h"),
    ("IDDevicesViewController.h", "sourcecode.c.h"),
    ("IDViewerViewController.h", "sourcecode.c.h"),
    ("IDSettings.h", "sourcecode.c.h"),
    ("IDSettingsViewController.h", "sourcecode.c.h"),
]
FRAMEWORKS = ["UIKit", "Foundation", "VideoToolbox", "CoreMedia",
              "CoreVideo", "QuartzCore", "ImageIO", "CoreImage", "AVFoundation",
              "AudioToolbox"]

file_ref = {}   # name -> id
build_file = {} # name -> id
fw_ref, fw_build = {}, {}
for name, _ in M + H:
    file_ref[name] = oid()
for name, _ in M:
    build_file[name] = oid()
for fw in FRAMEWORKS:
    fw_ref[fw] = oid()
    fw_build[fw] = oid()

proj_id = oid()
target_id = oid()
proj_cfg_list = oid()
target_cfg_list = oid()
debug_cfg, release_cfg = oid(), oid()
main_group, src_group, fw_group, products_group = oid(), oid(), oid(), oid()
product_id = oid()
sources_phase, frameworks_phase, resources_phase = oid(), oid(), oid()

# AppIcon asset catalog（资源）
ASSETCATALOG = "Assets.xcassets"
appicon_ref = oid()
appicon_build = oid()

lines = []
a = lines.append
a("// !$*UTF8*$!")
a("{")
a("\tarchiveVersion = 1;")
a("\tclasses = {")
a("\t};")
a("\tobjectVersion = 46;")
a("\tobjects = {")

# PBXBuildFile
a("\n/* Begin PBXBuildFile section */")
for name, _ in M:
    a(f"\t\t{build_file[name]} /* {name} in Sources */ = {{isa = PBXBuildFile; fileRef = {file_ref[name]} /* {name} */; }};")
for fw in FRAMEWORKS:
    a(f"\t\t{fw_build[fw]} /* {fw}.framework in Frameworks */ = {{isa = PBXBuildFile; fileRef = {fw_ref[fw]} /* {fw}.framework */; }};")
a(f"\t\t{appicon_build} /* Assets.xcassets in Resources */ = {{isa = PBXBuildFile; fileRef = {appicon_ref} /* Assets.xcassets */; }};")
a("\t/* End PBXBuildFile section */")

# PBXFileReference
a("\n/* Begin PBXFileReference section */")
for name, ftype in M + H:
    a(f"\t\t{file_ref[name]} /* {name} */ = {{isa = PBXFileReference; fileEncoding = 4; lastKnownFileType = {ftype}; path = {name}; sourceTree = \"<group>\"; }};")
for fw in FRAMEWORKS:
    a(f"\t\t{fw_ref[fw]} /* {fw}.framework */ = {{isa = PBXFileReference; lastKnownFileType = wrapper.framework; name = {fw}.framework; path = System/Library/Frameworks/{fw}.framework; sourceTree = SDKROOT; }};")
a(f"\t\t{appicon_ref} /* Assets.xcassets */ = {{isa = PBXFileReference; lastKnownFileType = folder.assetcatalog; path = Assets.xcassets; sourceTree = \"<group>\"; }};")
a(f"\t\t{product_id} /* iDisplayReceiver.app */ = {{isa = PBXFileReference; explicitFileType = wrapper.application; includeInIndex = 0; path = iDisplayReceiver.app; sourceTree = BUILT_PRODUCTS_DIR; }};")
a("\t/* End PBXFileReference section */")

# PBXFrameworksBuildPhase
a("\n/* Begin PBXFrameworksBuildPhase section */")
a(f"\t\t{frameworks_phase} /* Frameworks */ = {{")
a("\t\t\tisa = PBXFrameworksBuildPhase;")
a("\t\t\tbuildActionMask = 2147483647;")
a("\t\t\tfiles = (")
for fw in FRAMEWORKS:
    a(f"\t\t\t\t{fw_build[fw]} /* {fw}.framework in Frameworks */,")
a("\t\t\t);")
a("\t\t\trunOnlyForDeploymentPostprocessing = 0;")
a("\t\t};")
a("\t/* End PBXFrameworksBuildPhase section */")

# PBXGroup
a("\n/* Begin PBXGroup section */")
a(f"\t\t{main_group} = {{")
a("\t\t\tisa = PBXGroup;")
a(f"\t\t\tchildren = ({src_group} /* iDisplayReceiver */, {fw_group} /* Frameworks */, {products_group} /* Products */,);")
a("\t\t\tsourceTree = \"<group>\";")
a("\t\t};")
a(f"\t\t{src_group} /* iDisplayReceiver */ = {{")
a("\t\t\tisa = PBXGroup;")
a("\t\t\tchildren = (")
for name, _ in M + H:
    a(f"\t\t\t\t{file_ref[name]} /* {name} */,")
a(f"\t\t\t\t{appicon_ref} /* Assets.xcassets */,")
a("\t\t\t);")
a("\t\t\tpath = iDisplayReceiver;")
a("\t\t\tsourceTree = \"<group>\";")
a("\t\t};")
a(f"\t\t{fw_group} /* Frameworks */ = {{")
a("\t\t\tisa = PBXGroup;")
a("\t\t\tchildren = (")
for fw in FRAMEWORKS:
    a(f"\t\t\t\t{fw_ref[fw]} /* {fw}.framework */,")
a("\t\t\t);")
a("\t\t\tname = Frameworks;")
a("\t\t\tsourceTree = \"<group>\";")
a("\t\t};")
a(f"\t\t{products_group} /* Products */ = {{")
a("\t\t\tisa = PBXGroup;")
a(f"\t\t\tchildren = ({product_id} /* iDisplayReceiver.app */,);")
a("\t\t\tname = Products;")
a("\t\t\tsourceTree = \"<group>\";")
a("\t\t};")
a("\t/* End PBXGroup section */")

# PBXNativeTarget
a("\n/* Begin PBXNativeTarget section */")
a(f"\t\t{target_id} /* iDisplayReceiver */ = {{")
a("\t\t\tisa = PBXNativeTarget;")
a(f"\t\t\tbuildConfigurationList = {target_cfg_list} /* Build configuration list for PBXNativeTarget \"iDisplayReceiver\" */;")
a("\t\t\tbuildPhases = (")
a(f"\t\t\t\t{sources_phase} /* Sources */,")
a(f"\t\t\t\t{frameworks_phase} /* Frameworks */,")
a(f"\t\t\t\t{resources_phase} /* Resources */,")
a("\t\t\t);")
a("\t\t\tbuildRules = ();")
a("\t\t\tdependencies = ();")
a("\t\t\tname = iDisplayReceiver;")
a(f"\t\t\tproductName = iDisplayReceiver;")
a(f"\t\t\tproductReference = {product_id} /* iDisplayReceiver.app */;")
a("\t\t\tproductType = \"com.apple.product-type.application\";")
a("\t\t};")
a("\t/* End PBXNativeTarget section */")

# PBXProject
a("\n/* Begin PBXProject section */")
a(f"\t\t{proj_id} /* Project object */ = {{")
a("\t\t\tisa = PBXProject;")
a("\t\t\tattributes = {")
a("\t\t\t\tLastUpgradeCheck = 1170;")
a("\t\t\t\tTargetAttributes = {")
a(f"\t\t\t\t\t{target_id} = {{ CreatedOnToolsVersion = 11.7; }};")
a("\t\t\t\t};")
a("\t\t\t};")
a(f"\t\t\tbuildConfigurationList = {proj_cfg_list} /* Build configuration list for PBXProject \"iDisplayReceiver\" */;")
a("\t\t\tcompatibilityVersion = \"Xcode 8.0\";")
a("\t\t\tdevelopmentRegion = en;")
a("\t\t\thasScannedForEncodings = 0;")
a("\t\t\tknownRegions = (en, Base,);")
a(f"\t\t\tmainGroup = {main_group};")
a("\t\t\tproductRefGroup = " + products_group + " /* Products */;")
a("\t\t\tprojectDirPath = \"\";")
a("\t\t\tprojectRoot = \"\";")
a("\t\t\ttargets = (")
a(f"\t\t\t\t{target_id} /* iDisplayReceiver */,")
a("\t\t\t);")
a("\t\t};")
a("\t/* End PBXProject section */")

# PBXResourcesBuildPhase
a("\n/* Begin PBXResourcesBuildPhase section */")
a(f"\t\t{resources_phase} /* Resources */ = {{")
a("\t\t\tisa = PBXResourcesBuildPhase;")
a("\t\t\tbuildActionMask = 2147483647;")
a("\t\t\tfiles = (")
a(f"\t\t\t\t{appicon_build} /* Assets.xcassets in Resources */,")
a("\t\t\t);")
a("\t\t\trunOnlyForDeploymentPostprocessing = 0;")
a("\t\t};")
a("\t/* End PBXResourcesBuildPhase section */")

# PBXSourcesBuildPhase
a("\n/* Begin PBXSourcesBuildPhase section */")
a(f"\t\t{sources_phase} /* Sources */ = {{")
a("\t\t\tisa = PBXSourcesBuildPhase;")
a("\t\t\tbuildActionMask = 2147483647;")
a("\t\t\tfiles = (")
for name, _ in M:
    a(f"\t\t\t\t{build_file[name]} /* {name} in Sources */,")
a("\t\t\t);")
a("\t\t\trunOnlyForDeploymentPostprocessing = 0;")
a("\t\t};")
a("\t/* End PBXSourcesBuildPhase section */")

# XCBuildConfiguration
a("\n/* Begin XCBuildConfiguration section */")
for cid, name, is_debug in [(debug_cfg, "Debug", True), (release_cfg, "Release", False)]:
    opt = "-O0" if is_debug else "-O2"
    a(f"\t\t{cid} /* {name} */ = {{")
    a("\t\t\tisa = XCBuildConfiguration;")
    a("\t\t\tbuildSettings = {")
    a("\t\t\t\tASSETCATALOG_COMPILER_APPICON_NAME = AppIcon;")
    a("\t\t\t\tASSETCATALOG_COMPILER_GLOBAL_ACCENT_COLOR_NAME = AccentColor;")
    a("\t\t\t\tCLANG_ENABLE_MODULES = YES;")
    a("\t\t\t\tCLANG_ENABLE_OBJC_ARC = YES;")
    a("\t\t\t\tCODE_SIGN_STYLE = Automatic;")
    a("\t\t\t\tINFOPLIST_FILE = iDisplayReceiver/Info.plist;")
    a("\t\t\t\tPRODUCT_BUNDLE_IDENTIFIER = com.idisplayclone.receiver;")
    a("\t\t\t\tPRODUCT_NAME = iDisplayReceiver;")
    a("\t\t\t\tMARKETING_VERSION = 1.0.0;")
    a("\t\t\t\tCURRENT_PROJECT_VERSION = 1;")
    a("\t\t\t\tCOPY_PHASE_STRIP = NO;")
    a(f"\t\t\t\tDEBUG_INFORMATION_FORMAT = \"{'dwarf' if is_debug else 'dwarf-with-dsym'}\";")
    a("\t\t\t\tENABLE_TESTABILITY = YES;")
    a("\t\t\t\tGCC_C_LANGUAGE_STANDARD = gnu99;")
    a(f"\t\t\t\tGCC_OPTIMIZATION_LEVEL = {'0' if is_debug else 's'};")
    a("\t\t\t\tGCC_PREPROCESSOR_DEFINITIONS = (\"DEBUG=1\", \"$(inherited)\",);" if is_debug else "\t\t\t\tGCC_PREPROCESSOR_DEFINITIONS = (\"$(inherited)\",);")
    a(f"\t\t\t\tIPHONEOS_DEPLOYMENT_TARGET = 8.0;")
    a("\t\t\t\tMTL_ENABLE_DEBUG_INFO = YES;")
    a("\t\t\t\tONLY_ACTIVE_ARCH = YES;" if is_debug else "\t\t\t\tONLY_ACTIVE_ARCH = NO;")
    a("\t\t\t\tSDKROOT = iphoneos;")
    a("\t\t\t\tTARGETED_DEVICE_FAMILY = \"1,2\";")  # 1=iPhone/iPod, 2=iPad：iOS 与 iPadOS 均可安装
    a("\t\t\t\tALWAYS_SEARCH_USER_PATHS = NO;")
    a("\t\t\t};")
    a(f"\t\t\tname = {name};")
    a("\t\t};")
a("\t/* End XCBuildConfiguration section */")

# XCConfigurationList
a("\n/* Begin XCConfigurationList section */")
a(f"\t\t{proj_cfg_list} /* Build configuration list for PBXProject \"iDisplayReceiver\" */ = {{")
a("\t\t\tisa = XCConfigurationList;")
a("\t\t\tbuildConfigurations = (")
a(f"\t\t\t\t{debug_cfg} /* Debug */,")
a(f"\t\t\t\t{release_cfg} /* Release */,")
a("\t\t\t);")
a("\t\t\tdefaultConfigurationIsVisible = 0;")
a(f"\t\t\tdefaultConfigurationName = Release;")
a("\t\t};")
a(f"\t\t{target_cfg_list} /* Build configuration list for PBXNativeTarget \"iDisplayReceiver\" */ = {{")
a("\t\t\tisa = XCConfigurationList;")
a("\t\t\tbuildConfigurations = (")
a(f"\t\t\t\t{debug_cfg} /* Debug */,")
a(f"\t\t\t\t{release_cfg} /* Release */,")
a("\t\t\t);")
a("\t\t\tdefaultConfigurationIsVisible = 0;")
a(f"\t\t\tdefaultConfigurationName = Release;")
a("\t\t};")
a("\t/* End XCConfigurationList section */")

a("\t};")
a("\trootObject = " + proj_id + " /* Project object */;")
a("}")

out_dir = os.path.join(os.path.dirname(os.path.abspath(__file__)),
                       "..", "ipad", "iDisplayReceiver", "iDisplayReceiver.xcodeproj")
os.makedirs(out_dir, exist_ok=True)
out_path = os.path.join(out_dir, "project.pbxproj")
with open(out_path, "w", encoding="utf-8") as f:
    f.write("\n".join(lines) + "\n")
print("已生成:", out_path)
