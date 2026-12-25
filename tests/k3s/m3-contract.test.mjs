import {test} from 'node:test';
import assert from 'node:assert/strict';
import {matchesCatalog} from '../../src/GenericMcp.Delegation.Host/Portal/permissions.mjs';

const first = {name:'generic__list_items'};
const second = {name:'check__review'};
const grants = [first,second];

test('diagnostic compares tool names regardless of order', () => {
  assert(matchesCatalog(grants,{tools:[second,first]}));
});
test('an incomplete HTTP 200 aggregate is not a successful connection', () => {
  for (const tools of [[first],[second],[],null,[first,first],[second,{}],[first,{name:'other'}]])
    assert.equal(matchesCatalog(grants,{tools}),false);
});
test('a cursor or an unapproved additional tool requires a review', () => {
  assert.equal(matchesCatalog(grants,{tools:grants,nextCursor:'more'}),false);
  assert.equal(matchesCatalog(grants,{tools:[...grants,{name:'other'}]}),false);
  assert.equal(matchesCatalog([], {tools:[]}),false);
});
