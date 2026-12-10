#!/usr/bin/env bash
# Adds the step-by-step setup wizard to an MSI built by wixl, which can't author dialogs itself:
#   Welcome -> License -> Destination Folder -> Ready -> Progress -> Finish
# plus Repair/Remove when already installed, and the cancel, error and files-in-use dialogs.
# The dialogs live in installer/ui/*.idt (Windows Installer table exports); the license text is LICENSE,
# converted to RTF here. As usual for GPL software the license is shown for review, not as something to accept:
# the GPL itself says users don't need to accept it to run the program.
# Usage: installer/add-msi-ui.sh path/to/MannyConnect.msi path/to/LICENSE
set -euo pipefail
MSI=$(cd "$(dirname "$1")" && pwd)/$(basename "$1")
LICENSE_FILE=$2
UI_DIR="$(cd "$(dirname "$0")" && pwd)/ui"
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT

# LICENSE -> one-line RTF (IDT fields can't hold newlines or tabs): escape \ { }, one \par per line.
TAB=$'\t'
RTF='{\rtf1\ansi\ansicpg1252\deff0{\fonttbl{\f0\fnil Tahoma;}}\f0\fs16 '
RTF+=$(sed -e 's/\r$//' -e "s/$TAB/    /g" -e 's/\\/\\\\/g' -e 's/[{}]/\\&/g' -e 's/$/\\par /' "$LICENSE_FILE" | tr -d '\n')
RTF+='}'

cp "$UI_DIR"/*.idt "$WORK/"
RTF="$RTF" awk '{ i = index($0, "@LICENSE_RTF@"); if (i) $0 = substr($0, 1, i - 1) ENVIRON["RTF"] substr($0, i + 13) } 1' \
  "$UI_DIR/Control.idt" > "$WORK/Control.idt"
grep -q '@LICENSE_RTF@' "$WORK/Control.idt" && { echo "License text was not inserted" >&2; exit 1; }

# New tables are imported whole (every installer/ui/*.idt, including the empty standard UI tables the dialog
# handler needs); rows for tables wixl already wrote are added with SQL.
IMPORTS=()
for idt in "$WORK"/*.idt; do IMPORTS+=(-i "$(basename "$idt")"); done
SECURE=$(msiinfo export "$MSI" Property | awk -F'\t' '$1 == "SecureCustomProperties" { print $2 }' | tr -d '\r')
(cd "$WORK" && msibuild "$MSI" "${IMPORTS[@]}" \
  -q "INSERT INTO \`Property\` (\`Property\`, \`Value\`) VALUES ('DefaultUIFont', 'MCNormal')" \
  -q "INSERT INTO \`Property\` (\`Property\`, \`Value\`) VALUES ('ErrorDialog', 'ErrorDlg')" \
  -q "UPDATE \`Property\` SET \`Value\` = '${SECURE:+$SECURE;}INSTALLDIR' WHERE \`Property\` = 'SecureCustomProperties'" \
  -q "INSERT INTO \`InstallUISequence\` (\`Action\`, \`Condition\`, \`Sequence\`) VALUES ('WelcomeDlg', 'NOT Installed', 1297)" \
  -q "INSERT INTO \`InstallUISequence\` (\`Action\`, \`Condition\`, \`Sequence\`) VALUES ('MaintenanceDlg', 'Installed AND NOT RESUME AND NOT Preselected', 1298)" \
  -q "INSERT INTO \`InstallUISequence\` (\`Action\`, \`Sequence\`) VALUES ('ProgressDlg', 1299)" \
  -q "INSERT INTO \`InstallUISequence\` (\`Action\`, \`Sequence\`) VALUES ('ExitDialog', -1)" \
  -q "INSERT INTO \`InstallUISequence\` (\`Action\`, \`Sequence\`) VALUES ('UserExit', -2)" \
  -q "INSERT INTO \`InstallUISequence\` (\`Action\`, \`Sequence\`) VALUES ('FatalError', -3)")
echo "Added the setup wizard to $MSI"
