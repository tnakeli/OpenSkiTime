"""Validation of agent JSON output against the JSON Schemas in factory/schemas.

Implements exactly the subset the schemas use (object, array, string, integer, boolean, enum,
required, additionalProperties: false, maxLength, maxItems, minimum). Anything else is an error.
"""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any

SCHEMA_DIR = Path(__file__).resolve().parent.parent / "schemas"


class SchemaError(ValueError):
    pass


def load_schema(name: str) -> dict[str, Any]:
    return json.loads((SCHEMA_DIR / f"{name}.json").read_text(encoding="utf-8"))


def schema_bytes(name: str) -> bytes:
    return (SCHEMA_DIR / f"{name}.json").read_bytes()


def _check(value: Any, schema: dict[str, Any], where: str) -> None:
    kind = schema.get("type")
    if "enum" in schema and value not in schema["enum"]:
        raise SchemaError(f"{where}: {value!r} is not one of {schema['enum']}")
    if kind == "object":
        if not isinstance(value, dict):
            raise SchemaError(f"{where}: expected an object")
        properties = schema.get("properties", {})
        if schema.get("additionalProperties") is False:
            extra = set(value) - set(properties)
            if extra:
                raise SchemaError(f"{where}: unexpected fields {sorted(extra)}")
        for name in schema.get("required", []):
            if name not in value:
                raise SchemaError(f"{where}: missing field {name}")
        for name, sub in properties.items():
            if name in value:
                _check(value[name], sub, f"{where}.{name}")
    elif kind == "array":
        if not isinstance(value, list):
            raise SchemaError(f"{where}: expected an array")
        if len(value) > schema.get("maxItems", 1000):
            raise SchemaError(f"{where}: too many items")
        for index, item in enumerate(value):
            _check(item, schema["items"], f"{where}[{index}]")
    elif kind == "string":
        if not isinstance(value, str):
            raise SchemaError(f"{where}: expected a string")
        if len(value) > schema.get("maxLength", 100_000):
            raise SchemaError(f"{where}: string too long")
    elif kind == "integer":
        if not isinstance(value, int) or isinstance(value, bool):
            raise SchemaError(f"{where}: expected an integer")
        if value < schema.get("minimum", -(2**63)):
            raise SchemaError(f"{where}: below minimum")
    elif kind == "boolean":
        if not isinstance(value, bool):
            raise SchemaError(f"{where}: expected true or false")
    else:
        raise SchemaError(f"{where}: unsupported schema type {kind!r}")


def validate(name: str, value: Any) -> dict[str, Any]:
    schema = load_schema(name)
    _check(value, schema, name)
    return value
