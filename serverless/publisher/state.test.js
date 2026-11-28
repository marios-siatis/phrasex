'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { claim, recordContainer, recordPublished, expireClaim } = require('./state');

const pending = { version: 2, status: 'pending', scheduledAt: '2026-01-01T00:00:00Z' };
const now = Date.parse('2026-01-02T00:00:00Z');

test('claims only matching due posts', () => {
  assert.equal(claim(pending, 1, now, 1000), null);
  assert.equal(claim(pending, 2, now - 172800000, 1000), null);
  assert.equal(claim(pending, 2, now, 1000).status, 'claimed');
  assert.throws(() => claim({ ...pending, scheduledAt: 'invalid' }, 2, now, 1000));
});

test('records container before publication', () => {
  const claimed = claim(pending, 2, now, 1000);
  assert.throws(() => recordPublished(claimed, 'media'));
  assert.equal(recordPublished(recordContainer(claimed, 'container'), 'media').status, 'published');
});

test('expired claims require reconciliation, not automatic retry', () => {
  const claimed = claim(pending, 2, now, 1000);
  assert.equal(expireClaim(claimed, now + 1000).status, 'needs_reconciliation');
  const created = recordContainer(claimed, 'container');
  assert.equal(expireClaim(created, now + 1000).status, 'needs_reconciliation');
});
