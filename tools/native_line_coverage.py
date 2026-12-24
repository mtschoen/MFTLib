"""The Windows native line counts of a Microsoft.CodeCoverage.Console Cobertura report.

The counts come from the class `<line>` elements, never from the `line-rate` attribute: collector 17.14 computes that
attribute from the method lines and 18.x from the class lines, so the same coverage data would give two figures.
"""


def native_line_counts(root):
    """(covered, total) class lines of the one MFTLibNative package; any defect is a ValueError."""
    packages = root.findall("./packages/package[@name='MFTLibNative']")
    if len(packages) != 1:
        raise ValueError(f"{len(packages)} MFTLibNative packages, expected one")
    lines = packages[0].findall("./classes/class/lines/line")
    if not lines:
        raise ValueError("the MFTLibNative package has no class lines")
    covered = sum(int(line.get("hits", "")) > 0 for line in lines)
    return covered, len(lines)
