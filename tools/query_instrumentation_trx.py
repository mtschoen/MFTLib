import json
import sys
import xml.etree.ElementTree as ET
from pathlib import Path


def local_name(node):
    return node.tag.rsplit("}", 1)[-1]


def validate(path):
    path = Path(path)
    if not path.is_file():
        raise ValueError(f"Query instrumentation TRX not found: '{path}'.")

    try:
        root = ET.parse(path).getroot()
    except (OSError, ET.ParseError) as error:
        raise ValueError(
            f"Malformed query instrumentation TRX '{path}': {error}"
        ) from error

    if local_name(root) != "TestRun":
        raise ValueError(
            f"Malformed query instrumentation TRX '{path}': root element must be TestRun."
        )

    counters = [
        child
        for summary in root
        if local_name(summary) == "ResultSummary"
        for child in summary
        if local_name(child) == "Counters"
    ]
    if len(counters) != 1:
        raise ValueError(
            f"Malformed query instrumentation TRX '{path}': expected one Counters element, found {len(counters)}."
        )

    values = {}
    for name in ("total", "passed", "failed", "notExecuted"):
        raw = counters[0].get(name, "")
        if not raw.isdecimal():
            raise ValueError(
                f"Malformed query instrumentation TRX '{path}': invalid '{name}' counter '{raw}'."
            )
        values[name] = int(raw)

    results = next((node for node in root if local_name(node) == "Results"), None)
    not_executed = (
        0
        if results is None
        else sum(node.get("outcome", "").lower() == "notexecuted" for node in results)
    )

    if values["failed"] != 0:
        raise ValueError(
            f"Query instrumentation TRX reported {values['failed']} failed test(s)."
        )
    if values["notExecuted"] != 0 or not_executed != 0:
        raise ValueError(
            "Query instrumentation TRX reported skipped test(s) "
            f"(notExecuted={values['notExecuted']}, NotExecuted outcomes={not_executed})."
        )
    if values["total"] != values["passed"]:
        raise ValueError(
            f"Query instrumentation TRX total ({values['total']}) does not equal passed ({values['passed']})."
        )
    if values["passed"] < 23:
        raise ValueError(
            f"Query instrumentation TRX passed count ({values['passed']}) is below the required 23."
        )

    return {
        "Total": values["total"],
        "Passed": values["passed"],
        "Failed": values["failed"],
        "NotExecuted": values["notExecuted"],
    }


def main(arguments=None):
    arguments = sys.argv[1:] if arguments is None else arguments
    if len(arguments) != 1:
        raise SystemExit(f"Usage: {Path(sys.argv[0]).name} TRX_PATH")
    try:
        counts = validate(arguments[0])
    except ValueError as error:
        raise SystemExit(str(error)) from error
    print(json.dumps(counts))
    print(
        f"Query instrumentation tests passed: {counts['Passed']}/{counts['Total']} passed, 0 failed, 0 skipped."
    )


if __name__ == "__main__":
    main()
