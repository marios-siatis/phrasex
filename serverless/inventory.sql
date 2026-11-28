-- Read-only, aggregate-only source inventory. Run with psql against a restored
-- snapshot or a read-only database role. Never include credentials in output.
\set ON_ERROR_STOP on
BEGIN TRANSACTION READ ONLY;

-- Report identifiers only so a deployed schema that differs from the EF model
-- can be diagnosed without logging individual records.
SELECT table_name, array_agg(column_name ORDER BY ordinal_position) AS columns
FROM information_schema.columns WHERE table_schema = 'public'
GROUP BY table_name ORDER BY table_name;

SELECT 'users' AS entity, count(*) AS rows FROM public."Users"
UNION ALL SELECT 'user_category_links', count(*) FROM public."AppUserCategory";
SELECT count(*) AS normalized_email_collisions FROM (
    SELECT lower(btrim("Email")) FROM public."Users"
    GROUP BY lower(btrim("Email")) HAVING count(*) > 1
) collisions;
SELECT count(*) AS missing_preference_user_or_category
FROM public."AppUserCategory" p
LEFT JOIN public."Users" u ON u."Id" = p."AppUserId"
LEFT JOIN public.categories c ON c.id = p."CategoriesId"
WHERE u."Id" IS NULL OR c.id IS NULL;

SELECT 'quoteimages' AS entity, count(*) AS rows FROM public.quoteimages
UNION ALL SELECT 'categories', count(*) FROM public.categories
UNION ALL SELECT 'tags', count(*) FROM public.tags
UNION ALL SELECT 'quoteimagetags', count(*) FROM public.quoteimagetags
UNION ALL SELECT 'textquotes', count(*) FROM public.textquotes
UNION ALL SELECT 'instagramaccounts', count(*) FROM public.instagramaccounts
UNION ALL SELECT 'scheduledposts', count(*) FROM public.scheduledposts
UNION ALL SELECT 'collections', count(*) FROM public.collections
UNION ALL SELECT 'collectionquoteimages', count(*) FROM public.collectionquoteimages
UNION ALL SELECT 'sitebrandings', count(*) FROM public.sitebrandings
ORDER BY entity;

SELECT posted, count(*) AS rows FROM public.scheduledposts GROUP BY posted ORDER BY posted;

SELECT 'missing_collection_owner' AS issue, count(*) AS rows
FROM public.collections c LEFT JOIN public."Users" u ON u."Id" = c.createdbyid
WHERE u."Id" IS NULL
UNION ALL
SELECT 'missing_quote_creator', count(*)
FROM public.quoteimages q LEFT JOIN public."Users" u ON u."Id" = q.createdbyid
WHERE q.createdbyid IS NOT NULL AND u."Id" IS NULL
UNION ALL
SELECT 'multiple_pending_posts_per_quote', count(*) FROM (
    SELECT quoteimageid FROM public.scheduledposts WHERE NOT posted
    GROUP BY quoteimageid HAVING count(*) > 1
) duplicate_claims;

SELECT 'missing_scheduled_quote' AS issue, count(*) AS rows
FROM public.scheduledposts p LEFT JOIN public.quoteimages q ON q.id = p.quoteimageid
WHERE q.id IS NULL
UNION ALL
SELECT 'missing_scheduled_account', count(*)
FROM public.scheduledposts p LEFT JOIN public.instagramaccounts a ON a.id = p.instagramaccountid
WHERE a.id IS NULL;

SELECT 'missing_collection_quote' AS issue, count(*) AS rows
FROM public.collectionquoteimages r LEFT JOIN public.quoteimages q ON q.id = r.quoteimagesid
WHERE q.id IS NULL
UNION ALL
SELECT 'missing_collection', count(*)
FROM public.collectionquoteimages r LEFT JOIN public.collections c ON c.id = r.collectionsid
WHERE c.id IS NULL
UNION ALL
SELECT 'missing_tag_quote', count(*)
FROM public.quoteimagetags r LEFT JOIN public.quoteimages q ON q.id = r.quoteimagesid
WHERE q.id IS NULL
UNION ALL
SELECT 'missing_tag', count(*)
FROM public.quoteimagetags r LEFT JOIN public.tags t ON t.id = r.tagsid
WHERE t.id IS NULL;

-- An already-published post without an external ID cannot be assumed safe to
-- republish. Record its count for manual reconciliation, never token values.
SELECT count(*) AS published_without_instagram_media_id
FROM public.scheduledposts
WHERE posted = true AND (instagrammediaid IS NULL OR btrim(instagrammediaid) = '');

COMMIT;
