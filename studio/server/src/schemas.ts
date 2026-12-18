import path from "node:path";
import Ajv2020 from "ajv/dist/2020.js";
import type { ErrorObject, ValidateFunction } from "ajv";
import { readJson } from "./fsx.js";

/**
 * JSON Schema validation with the schemas committed under schemas/ (generated from the C# DTOs, or hand-written for
 * the logbook). The Control Room validates what it writes and what agents write with the same contract FluidForge reads.
 */
export class SchemaRegistry {
  private readonly ajv = new Ajv2020({ allErrors: true, strict: false, allowUnionTypes: true });
  private readonly cache = new Map<string, ValidateFunction>();

  constructor(private readonly schemasDir: string) {}

  validator(file: string): ValidateFunction | null {
    const cached = this.cache.get(file);
    if (cached) return cached;
    const schema = readJson<Record<string, unknown>>(path.join(this.schemasDir, file));
    if (!schema) return null;
    const copy = { ...schema };
    delete copy.$id;
    const fn = this.ajv.compile(copy);
    this.cache.set(file, fn);
    return fn;
  }

  /** Human-readable problems; empty when valid or when the schema is missing (reported separately). */
  validate(file: string, value: unknown): string[] {
    const fn = this.validator(file);
    if (!fn) return [`schema ${file} not found`];
    if (fn(value)) return [];
    return (fn.errors ?? []).map(formatError);
  }
}

function formatError(e: ErrorObject): string {
  const where = e.instancePath ? e.instancePath.replace(/^\//, "").replace(/\//g, ".") : "(root)";
  if (e.keyword === "additionalProperties") return `${where}: unknown field '${(e.params as { additionalProperty: string }).additionalProperty}'`;
  if (e.keyword === "enum") return `${where}: must be one of ${((e.params as { allowedValues: unknown[] }).allowedValues).join(", ")}`;
  return `${where}: ${e.message ?? e.keyword}`;
}
