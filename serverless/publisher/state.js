'use strict';

// Pure state transitions. External calls and durable conditional writes must be
// supplied by the publisher before this module can be used in production.
function claim(post, version, now, leaseMs) {
  if (!Number.isInteger(version) || version !== post.version) return null;
  if (!Number.isFinite(now) || !Number.isFinite(leaseMs) || leaseMs <= 0) throw new Error('Invalid lease');
  const scheduledAt = Date.parse(post.scheduledAt);
  if (!Number.isFinite(scheduledAt)) throw new Error('Invalid scheduled time');
  if (post.status !== 'pending' || scheduledAt > now) return null;
  return { ...post, status: 'claimed', leaseUntil: now + leaseMs };
}

function recordContainer(post, containerId) {
  if (post.status !== 'claimed' || !containerId) throw new Error('Cannot record container');
  return { ...post, status: 'container_created', containerId };
}

function recordPublished(post, mediaId) {
  if (post.status !== 'container_created' || !post.containerId || !mediaId) throw new Error('Cannot record publication');
  return { ...post, status: 'published', mediaId };
}

// An expired claim cannot be retried blindly: the remote outcome may be unknown.
function expireClaim(post, now) {
  if (!['claimed', 'container_created'].includes(post.status) || post.leaseUntil > now) return post;
  return { ...post, status: 'needs_reconciliation' };
}

module.exports = { claim, recordContainer, recordPublished, expireClaim };
