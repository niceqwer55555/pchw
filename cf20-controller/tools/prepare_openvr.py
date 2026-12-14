"""Keep Valve's ABI declarations while omitting unused optional STL helpers."""

from pathlib import Path
import sys


def without_helpers(header: str, start: str, stop: str, replacement: str = "") -> str:
    first = header.index(start)
    last = header.index(stop, first + len(start))
    return header[:first] + replacement + header[last:]


source, destination = (Path(arg) for arg in sys.argv[1:3])
text = source.read_text(encoding="utf-8-sig")
text = text.replace("#include <string>\n#include <vector>\n", "", 1)
text = without_helpers(text, "class CVRPropertyHelpers", "// ivrdriverinput.h", "}\n\n")
text = without_helpers(text, "class CVRHiddenAreaHelpers", "// ivrwatchdoghost.h", "}\n\n")
text = without_helpers(text, "\tinline IVRDriverContext *&VRDriverContext()", "#endif // OPENVR_INTERFACE_INTERNAL")
destination.write_text("// OpenVR 2.15.6 ABI declarations. See the adjacent Valve license.\n" + text,
                       encoding="utf-8")
