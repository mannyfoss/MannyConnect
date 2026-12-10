# Generates installer/ui/*.idt, the setup wizard's dialog tables (run: python3 installer/ui/generate.py).
# The .idt files are committed; installer/add-msi-ui.sh imports them, so building the MSI needs no Python.
import os, sys
out = sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.abspath(__file__))
B, N, C = (180, 243, 56, 17), (236, 243, 56, 17), (304, 243, 56, 17)
TXT = 196611      # Visible | Enabled | Transparent | NoPrefix
SHIELD = 8388611  # Visible | Enabled | ElevationShield
dialogs, controls, events, conds = [], [], [], []

def dlg(name, first, default, cancel, title="[ProductName] Setup", w=370, h=270, attr=3):
    dialogs.append([name, 50, 50, w, h, attr, title, first, default, cancel])

def ctl(d, name, typ, x, y, w, h, attr, prop="", text="", nxt=""):
    controls.append([d, name, typ, x, y, w, h, attr, prop, text, nxt, ""])

def ev(d, c, event, arg, cond="1", order=1):
    events.append([d, c, event, arg, cond, order])

def nav(d, back=None, nxt=None, next_text="&Next", next_attr=3, cancel_attr=3, first_next=None, back_next="Next"):
    """Bottom line plus Back / Next / Cancel. Tab order: ... -> Back -> Next -> Cancel -> first_next."""
    ctl(d, "BottomLine", "Line", 0, 234, 370, 0, 1)
    ctl(d, "Back", "PushButton", *B, 3 if back else 1, "", "&Back", back_next)
    ctl(d, "Next", "PushButton", *N, next_attr, "", next_text, "Cancel")
    ctl(d, "Cancel", "PushButton", *C, cancel_attr, "", "Cancel", first_next or "Back")
    if back: ev(d, "Back", "NewDialog", back)
    if nxt: ev(d, "Next", "NewDialog", nxt)
    if cancel_attr & 2: ev(d, "Cancel", "SpawnDialog", "CancelDlg")

def banner(d, title, desc):
    ctl(d, "BannerTitle", "Text", 15, 8, 340, 15, TXT, "", "{\\MCTitle}" + title)
    ctl(d, "BannerDesc", "Text", 25, 25, 330, 15, TXT, "", desc)
    ctl(d, "BannerLine", "Line", 0, 44, 370, 0, 1)

def big(d, title, desc):
    ctl(d, "Title", "Text", 20, 20, 330, 40, TXT, "", "{\\MCBig}" + title)
    ctl(d, "Description", "Text", 20, 70, 330, 80, TXT, "", desc)

# 1. Welcome
dlg("WelcomeDlg", "Next", "Next", "Cancel")
big("WelcomeDlg", "Welcome to the [ProductName] [ProductVersion] Setup Wizard",
    "Setup will take you through installing [ProductName] on this computer, one step at a time: "
    "the license, where to install it, and a final check before anything is changed.  "
    "Click Next to continue, or Cancel to exit Setup.")
# Shown only when an earlier MannyConnect is installed (FindRelatedProducts sets WIX_UPGRADE_DETECTED).
ctl("WelcomeDlg", "UpgradeNote", "Text", 20, 155, 330, 60, TXT & ~1, "",
    "An earlier version of [ProductName] is installed on this computer.  "
    "Setup will uninstall it and then install [ProductName] [ProductVersion] in the same place. "
    "Your connections and settings are kept. Click Cancel to keep the installed version.")
conds.append(["WelcomeDlg", "UpgradeNote", "Show", "WIX_UPGRADE_DETECTED"])
nav("WelcomeDlg", nxt="LicenseAgreementDlg", first_next="Next")

# 2. License (GPL: shown for review; no "I accept" needed to install or use the program)
dlg("LicenseAgreementDlg", "Next", "Next", "Cancel")
banner("LicenseAgreementDlg", "License", "Please review the license terms before installing [ProductName].")
ctl("LicenseAgreementDlg", "LicenseText", "ScrollableText", 20, 52, 330, 150, 7, "", "@LICENSE_RTF@", "Back")
ctl("LicenseAgreementDlg", "LicenseNote", "Text", 20, 206, 330, 24, TXT, "",
    "[ProductName] is free software. The GNU GPL gives you the right to copy, change and share it; you don't need to "
    "accept it to install or use [ProductName]. Click Next to continue.")
nav("LicenseAgreementDlg", back="WelcomeDlg", nxt="InstallDirDlg", first_next="LicenseText")

# 3. Destination folder
dlg("InstallDirDlg", "Folder", "Next", "Cancel")
banner("InstallDirDlg", "Destination Folder", "Click Next to install to this folder, or type a different one.")
ctl("InstallDirDlg", "FolderLabel", "Text", 20, 60, 330, 15, 3, "", "Install [ProductName] to:", "")
ctl("InstallDirDlg", "Folder", "PathEdit", 20, 76, 330, 18, 7, "INSTALLDIR", "", "Back")
nav("InstallDirDlg", back="LicenseAgreementDlg", first_next="Folder")
ev("InstallDirDlg", "Next", "SetTargetPath", "INSTALLDIR", order=1)
ev("InstallDirDlg", "Next", "NewDialog", "VerifyReadyDlg", order=2)

# 4. Ready to install
dlg("VerifyReadyDlg", "Next", "Next", "Cancel")
banner("VerifyReadyDlg", "Ready to Install [ProductName]", "Setup is ready to install [ProductName] [ProductVersion].")
ctl("VerifyReadyDlg", "Text", "Text", 25, 60, 320, 40, TXT, "",
    "Click Install to begin. Click Back to review or change any of your choices, or Cancel to exit Setup.")
ctl("VerifyReadyDlg", "Destination", "Text", 25, 105, 320, 30, TXT, "", "Destination folder:  [INSTALLDIR]")
nav("VerifyReadyDlg", back="InstallDirDlg", next_text="&Install", next_attr=SHIELD, first_next="Back")
ev("VerifyReadyDlg", "Next", "EndDialog", "Return")

# Already installed: repair or remove
dlg("MaintenanceDlg", "RepairButton", "Cancel", "Cancel")
banner("MaintenanceDlg", "Repair or Remove [ProductName]", "[ProductName] [ProductVersion] is already installed on this computer.")
ctl("MaintenanceDlg", "RepairButton", "PushButton", 30, 65, 80, 17, SHIELD, "", "&Repair", "RemoveButton")
ctl("MaintenanceDlg", "RepairText", "Text", 120, 67, 230, 30, TXT, "",
    "Puts back missing or damaged program files, shortcuts and registry entries.")
ctl("MaintenanceDlg", "RemoveButton", "PushButton", 30, 110, 80, 17, SHIELD, "", "Re&move", "Cancel")
ctl("MaintenanceDlg", "RemoveText", "Text", 120, 112, 230, 30, TXT, "",
    "Removes [ProductName] from this computer. Your settings and connection files are kept.")
ctl("MaintenanceDlg", "BottomLine", "Line", 0, 234, 370, 0, 1)
ctl("MaintenanceDlg", "Cancel", "PushButton", *C, 3, "", "Cancel", "RepairButton")
ev("MaintenanceDlg", "RepairButton", "ReinstallMode", "ecmus", order=1)
ev("MaintenanceDlg", "RepairButton", "Reinstall", "ALL", order=2)
ev("MaintenanceDlg", "RepairButton", "EndDialog", "Return", order=3)
ev("MaintenanceDlg", "RemoveButton", "Remove", "ALL", order=1)
ev("MaintenanceDlg", "RemoveButton", "EndDialog", "Return", order=2)
ev("MaintenanceDlg", "Cancel", "SpawnDialog", "CancelDlg")

# Progress (modeless)
dlg("ProgressDlg", "Cancel", "Cancel", "Cancel", attr=1)
banner("ProgressDlg", "[ProductName] Setup", "Please wait while Setup works. This may take a minute.")
ctl("ProgressDlg", "StatusLabel", "Text", 20, 75, 50, 12, 3, "", "Status:")
ctl("ProgressDlg", "ActionText", "Text", 70, 75, 280, 12, 3, "", "")
ctl("ProgressDlg", "ProgressBar", "ProgressBar", 20, 92, 330, 12, 65537, "", "Progress done")
nav("ProgressDlg", next_attr=1, first_next="Cancel", back_next="Next")
mapping = [["ProgressDlg", "ActionText", "ActionText", "Text"],
           ["ProgressDlg", "ProgressBar", "SetProgress", "Progress"]]

# Endings
for name, title, desc, ret in [
    ("ExitDialog", "Completed the [ProductName] Setup Wizard", "Click Finish to exit Setup.", "Return"),
    ("UserExit", "[ProductName] Setup was interrupted",
     "Your system has not been modified. To install [ProductName] later, run Setup again. Click Finish to exit Setup.", "Exit"),
    ("FatalError", "[ProductName] Setup ended prematurely",
     "Setup ended because of an error. Your system has not been modified. To try again later, run Setup again. Click Finish to exit Setup.", "Exit"),
]:
    dlg(name, "Finish", "Finish", "Finish")
    big(name, title, desc)
    ctl(name, "BottomLine", "Line", 0, 234, 370, 0, 1)
    ctl(name, "Finish", "PushButton", *N, 3, "", "&Finish", "Finish")
    ev(name, "Finish", "EndDialog", ret)

# Cancel confirmation
dlg("CancelDlg", "No", "No", "No", w=260, h=85)
ctl("CancelDlg", "Text", "Text", 20, 15, 220, 30, TXT, "", "Are you sure you want to cancel [ProductName] Setup?")
ctl("CancelDlg", "Yes", "PushButton", 72, 57, 56, 17, 3, "", "&Yes", "No")
ctl("CancelDlg", "No", "PushButton", 132, 57, 56, 17, 3, "", "&No", "Yes")
ev("CancelDlg", "Yes", "EndDialog", "Exit")
ev("CancelDlg", "No", "EndDialog", "Return")

# Error messages (ErrorDialog property); Windows Installer picks which buttons show
dlg("ErrorDlg", "ErrorText", "O", "C", w=270, h=105, attr=65539)
ctl("ErrorDlg", "ErrorText", "Text", 20, 15, 230, 60, 131075, "", "Information text", "A")
buttons = [("A", "&Abort", "ErrorAbort"), ("C", "&Cancel", "ErrorCancel"), ("I", "&Ignore", "ErrorIgnore"),
           ("N", "&No", "ErrorNo"), ("O", "&OK", "ErrorOk"), ("R", "&Retry", "ErrorRetry"), ("Y", "&Yes", "ErrorYes")]
for i, (bid, text, arg) in enumerate(buttons):
    ctl("ErrorDlg", bid, "PushButton", 100, 80, 56, 17, 3, "", text, buttons[(i + 1) % len(buttons)][0])
    ev("ErrorDlg", bid, "EndDialog", arg)

# Files in use (e.g. MannyConnect is running during an upgrade)
dlg("FilesInUse", "Retry", "Retry", "Exit", attr=19)
banner("FilesInUse", "Files in Use", "Some files that need to be updated are in use.")
ctl("FilesInUse", "Text", "Text", 20, 55, 330, 30, TXT, "",
    "These applications are using files Setup needs to update. Close them, then click Retry, or click Exit to leave Setup.")
ctl("FilesInUse", "List", "ListBox", 20, 87, 330, 130, 7, "FileInUseProcess", "", "Retry")
ctl("FilesInUse", "BottomLine", "Line", 0, 234, 370, 0, 1)
ctl("FilesInUse", "Exit", "PushButton", 166, 243, 56, 17, 3, "", "E&xit", "Ignore")
ctl("FilesInUse", "Ignore", "PushButton", 235, 243, 56, 17, 3, "", "&Ignore", "Retry")
ctl("FilesInUse", "Retry", "PushButton", 304, 243, 56, 17, 3, "", "&Retry", "Exit")
ev("FilesInUse", "Exit", "EndDialog", "Exit")
ev("FilesInUse", "Ignore", "EndDialog", "Ignore")
ev("FilesInUse", "Retry", "EndDialog", "Retry")

# Tab order: one closed loop per dialog (first entry gets focus first). Every other control (text, lines,
# progress bar) has no Control_Next. A control outside the loop that points into it is an error (2814).
TAB = {
    "WelcomeDlg": ["Next", "Cancel", "Back"],
    "LicenseAgreementDlg": ["Next", "Cancel", "LicenseText", "Back"],
    "InstallDirDlg": ["Folder", "Back", "Next", "Cancel"],
    "VerifyReadyDlg": ["Next", "Cancel", "Back"],
    "MaintenanceDlg": ["RepairButton", "RemoveButton", "Cancel"],
    "ProgressDlg": ["Cancel", "Back", "Next"],
    "ExitDialog": ["Finish"], "UserExit": ["Finish"], "FatalError": ["Finish"],
    "CancelDlg": ["No", "Yes"],
    "ErrorDlg": ["A", "C", "I", "N", "O", "R", "Y"],
    "FilesInUse": ["Retry", "Ignore", "Exit", "List"],
}
names = {(c[0], c[1]) for c in controls}
for d in dialogs:
    order = TAB[d[0]]
    assert all((d[0], c) in names for c in order), d[0]
    d[7] = order[0]  # Control_First
    for c in controls:
        if c[0] == d[0]:
            c[10] = order[(order.index(c[1]) + 1) % len(order)] if c[1] in order else ""

def write(name, header, types, key, rows):
    with open(os.path.join(out, name + ".idt"), "w", newline="\r\n") as f:
        f.write("\t".join(header) + "\n" + "\t".join(types) + "\n" + key + "\n")
        for r in rows:
            f.write("\t".join(str(v) for v in r) + "\n")

write("Dialog", ["Dialog", "HCentering", "VCentering", "Width", "Height", "Attributes", "Title", "Control_First", "Control_Default", "Control_Cancel"],
      ["s72", "i2", "i2", "i2", "i2", "I4", "L128", "s50", "S50", "S50"], "Dialog\tDialog", dialogs)
write("Control", ["Dialog_", "Control", "Type", "X", "Y", "Width", "Height", "Attributes", "Property", "Text", "Control_Next", "Help"],
      ["s72", "s50", "s20", "i2", "i2", "i2", "i2", "I4", "S72", "L0", "S50", "L50"], "Control\tDialog_\tControl", controls)
write("ControlEvent", ["Dialog_", "Control_", "Event", "Argument", "Condition", "Ordering"],
      ["s72", "s50", "s50", "s255", "S255", "I2"], "ControlEvent\tDialog_\tControl_\tEvent\tArgument\tCondition", events)
write("EventMapping", ["Dialog_", "Control_", "Event", "Attribute"],
      ["s72", "s50", "s50", "s50"], "EventMapping\tDialog_\tControl_\tEvent", mapping)
write("TextStyle", ["TextStyle", "FaceName", "Size", "Color", "StyleBits"],
      ["s72", "s32", "i2", "I4", "I2"], "TextStyle\tTextStyle",
      [["MCNormal", "Tahoma", 8, "", ""], ["MCBig", "Tahoma", 12, "", ""], ["MCTitle", "Tahoma", 9, "", 1]])

# Standard UI tables the dialog handler expects to exist even when this wizard doesn't use them
# (without them Windows Installer stops with error 2881, "CMsiHandler initialization failed").
write("ControlCondition", ["Dialog_", "Control_", "Action", "Condition"],
      ["s72", "s50", "s50", "s255"], "ControlCondition\tDialog_\tControl_\tAction\tCondition", conds)
write("CheckBox", ["Property", "Value"], ["s72", "S64"], "CheckBox\tProperty", [])
write("RadioButton", ["Property", "Order", "Value", "X", "Y", "Width", "Height", "Text", "Help"],
      ["s72", "i2", "s64", "i2", "i2", "i2", "i2", "L64", "L50"], "RadioButton\tProperty\tOrder", [])
write("ListBox", ["Property", "Order", "Value", "Text"], ["s72", "i2", "s64", "L64"], "ListBox\tProperty\tOrder", [])
write("ComboBox", ["Property", "Order", "Value", "Text"], ["s72", "i2", "s64", "L64"], "ComboBox\tProperty\tOrder", [])
write("ListView", ["Property", "Order", "Value", "Text", "Binary_"], ["s72", "i2", "s64", "L64", "S72"], "ListView\tProperty\tOrder", [])
write("Billboard", ["Billboard", "Feature_", "Action", "Ordering"], ["s72", "s38", "S50", "I2"], "Billboard\tBillboard", [])
write("BBControl", ["Billboard_", "BBControl", "Type", "X", "Y", "Width", "Height", "Attributes", "Text"],
      ["s50", "s50", "s50", "i2", "i2", "i2", "i2", "I4", "L50"], "BBControl\tBillboard_\tBBControl", [])
write("UIText", ["Key", "Text"], ["s72", "L255"], "UIText\tKey", [
    ["AbsentPath", ""], ["bytes", "bytes"], ["GB", "GB"], ["KB", "KB"], ["MB", "MB"],
    ["MenuAbsent", "Entire feature will be unavailable"], ["MenuLocal", "Will be installed on local hard drive"],
    ["NewFolder", "Folder|New Folder"],
    ["SelAbsentAbsent", "This feature will remain uninstalled"], ["SelLocalLocal", "This feature will remain on your local hard drive"],
    ["SelParentCostNegNeg", "This feature frees up [1] on your hard drive."],
    ["SelParentCostPosPos", "This feature requires [1] on your hard drive."],
    ["TimeRemaining", "Time remaining: {[1] minutes }{[2] seconds}"],
    ["VolumeCostAvailable", "Available"], ["VolumeCostDifference", "Difference"], ["VolumeCostRequired", "Required"],
    ["VolumeCostSize", "Disk Size"], ["VolumeCostVolume", "Volume"],
])
