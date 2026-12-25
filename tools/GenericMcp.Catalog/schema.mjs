import { z } from 'zod';

const name = z.string().regex(/^[a-z][a-z0-9_]{0,63}$/);
const scope = z.string().regex(/^[a-z][a-z0-9]*\.[a-z]+$/);
const field = z.string().regex(/^[a-zA-Z][a-zA-Z0-9_]{0,63}$/);
const scalar = z.enum(['string', 'integer', 'number']);
const parameter = z.strictObject({
  type: z.union([scalar, z.tuple([scalar, z.literal('null')])]),
  description: z.string().optional(),
  format: z.enum(['uuid', 'date-time']).optional(),
  default: z.union([z.null(), z.number()]).optional()
});
const sdk = z.strictObject({
  name, description: z.string().min(1),
  inputSchema: z.strictObject({
    type: z.literal('object'), properties: z.record(field, parameter),
    required: z.array(field).min(1).optional()
  }),
  annotations: z.strictObject({readOnlyHint: z.literal(true)})
});
const service = z.strictObject({
  path: z.string().regex(/^\/[a-z]+$/),
  forwardHeaders: z.array(z.strictObject({name: z.string(), backendHeader: z.string().optional()})).length(1),
  gatewayScope: scope, requiredClaims: z.record(name, z.string()),
  audience: z.string().optional(), auditPath: z.string().optional()
});
const args = z.record(field, z.union([z.string(), z.number()]));
const tool = z.strictObject({
  publicName: z.string().regex(/^[a-z][a-z0-9]*__[a-z][a-z0-9_]{0,63}$/),
  service: z.enum(['generic', 'order']), sdk,
  operation: z.enum(['metadata', 'row.list', 'row.get', 'row.count', 'row.export', 'business.read']),
  resource: z.string().min(1), contractVersion: z.literal(1),
  retryOnSession404: z.literal(true),
  delegation: z.strictObject({target: name, from: field, to: field, maxUses: z.literal(1)}).optional(),
  resultEncoding: z.enum(['json-text', 'csv-text']),
  sample: z.strictObject({arguments: args, result: z.json()}),
  rejectedArguments: z.array(args)
});

// This schema describes the frozen phase-2 profile only, not a runtime authorization API.
export const registry = z.strictObject({
  $schema: z.literal('./registry.schema.json'),
  profile: z.literal('phase2-readonly-v1'),
  entryScope: scope,
  services: z.strictObject({generic: service, order: service}),
  tools: z.array(tool).length(8)
});

export const jsonSchema = z.toJSONSchema(registry, {reused: 'ref', target: 'draft-2020-12'});
