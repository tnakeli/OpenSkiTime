// A small JSON Schema validator for the keywords the Live API schema uses. It is stricter than the schema in one way: an
// undocumented property is an error, so that everything the server sends is documented. An unknown keyword throws.
const annotations = new Set(['$schema', '$id', '$defs', 'title', 'description', 'format', 'deprecated', 'default', 'additionalProperties']);
export function validate(root, name, value, references = {}) {
  const errors = [];
  check(root, root.$defs[name] ?? fail(`Unknown schema ${name}`), value, name, errors, references);
  return errors;
}
const fail = message => { throw new Error(message); };
const typeOf = value => value === null ? 'null' : Array.isArray(value) ? 'array' : Number.isInteger(value) ? 'integer' : typeof value;
function check(root, schema, value, at, errors, references) {
  for (const [keyword, rule] of Object.entries(schema)) {
    if (annotations.has(keyword) || keyword === 'properties') continue;
    if (keyword === '$ref') {
      const [file, fragment] = rule.split('#');
      const document = file ? references[file] ?? fail(`Unknown schema file ${file}`) : root;
      const target = document.$defs[fragment.replace('/$defs/', '')] ?? fail(`Unknown reference ${rule}`);
      check(document, target, value, at, errors, references);
    } else if (keyword === 'type') {
      const types = [rule].flat();
      if (!types.includes(typeOf(value))) errors.push(`${at}: ${typeOf(value)} is not ${types.join(' or ')}`);
    } else if (keyword === 'required') {
      if (typeOf(value) === 'object') for (const key of rule) if (!(key in value)) errors.push(`${at}: ${key} is missing`);
    } else if (keyword === 'const') {
      if (value !== rule) errors.push(`${at}: expected ${JSON.stringify(rule)}`);
    } else if (keyword === 'if') {
      const condition = [];
      check(root, rule, value, at, condition, references);
      if (condition.length === 0 && schema.then) check(root, schema.then, value, at, errors, references);
    } else if (keyword === 'then') {
      continue;
    } else if (keyword === 'enum') {
      if (!rule.includes(value)) errors.push(`${at}: ${JSON.stringify(value)} is not allowed`);
    } else if (keyword === 'minimum') {
      if (typeof value === 'number' && value < rule) errors.push(`${at}: ${value} is below ${rule}`);
    } else if (keyword === 'minLength' || keyword === 'maxLength') {
      if (typeof value === 'string') {
        const length = [...value].length;
        if (keyword === 'minLength' ? length < rule : length > rule) errors.push(`${at}: length violates ${keyword} ${rule}`);
      }
    } else if (keyword === 'maxItems') {
      if (Array.isArray(value) && value.length > rule) errors.push(`${at}: too many items (maximum ${rule})`);
    } else if (keyword === 'pattern') {
      if (typeof value === 'string' && !new RegExp(rule, 'u').test(value)) errors.push(`${at}: ${value} does not match ${rule}`);
    } else if (keyword === 'items') {
      if (Array.isArray(value)) value.forEach((item, i) => check(root, rule, item, `${at}[${i}]`, errors, references));
    } else if (keyword === 'oneOf') {
      const attempts = rule.map(option => { const found = []; check(root, option, value, at, found, references); return found; });
      // A null option explains nothing about an object; report the errors of the option of the same kind.
      if (attempts.filter(found => found.length === 0).length !== 1) {
        const closest = attempts.reduce((a, b) => a.length <= b.length ? a : b);
        errors.push(...(closest.length ? closest : [`${at}: more than one schema matches`]));
      }
    } else fail(`Unsupported schema keyword ${keyword} at ${at}`);
  }
  if (schema.properties && typeOf(value) === 'object') {
    for (const [key, item] of Object.entries(value)) {
      if (!schema.properties[key] && schema.type === 'object') errors.push(`${at}: ${key} is not documented`);
      else if (schema.properties[key]) check(root, schema.properties[key], item, `${at}.${key}`, errors, references);
    }
  }
}
