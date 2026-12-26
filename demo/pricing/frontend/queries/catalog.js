// The catalog of the demo: the roles and the blocks of queries. Shape of an item (the app tolerates missing optional fields):
//   id, title, features: ['AGG-02'], summary, explanation (markdown-lite), query, variables?, role?, headers?,
//   chart?: { type, x, y, source }, expectError?, notes?: []
// Every query of the blocks is checked against a live backend by `node tools/check-queries.mjs`.

import { roles } from './roles.js';
import start from './blocks/start.js';
import reservations from './blocks/reservations.js';
import instances from './blocks/instances.js';
import relations from './blocks/relations.js';
import filters from './blocks/filters.js';
import graphql from './blocks/graphql.js';
import paging from './blocks/paging.js';
import safety from './blocks/safety.js';
import security from './blocks/security.js';
import ops from './blocks/ops.js';
import transport from './blocks/transport.js';

export { roles };

// The text under the heading of the catalog page.
export const lead = 'Готові GraphQL-запити до прайс-листа AWS на EC2: 6,6 мільйона цін і 63 тисячі продуктів Франкфурта. Кожен блок показує окремі можливості бібліотеки: оберіть запит, прочитайте пояснення, виконайте його і подивіться на результат, згенерований SQL та статистику сканування.';

export const blocks = [start, reservations, instances, relations, filters, graphql, paging, safety, security, ops, transport];
