# MCP Server & AI Integration

## Overview

The MCP (Model Context Protocol) server is built into the API process at the `/mcp` endpoint. It allows AI agents (Claude Code, etc.) to read, write, and search articles through the standard MCP protocol.

## Transport

- Streamable HTTP (SSE) at `/mcp`
- Authentication: Bearer token in the `Authorization` HTTP header
- Auto-unlock: AgentAuthMiddleware decrypts the Master DEK from the bearer token on the first request — but only for an agent owned by a superadmin. An ordinary user's agent has no wrapped DEK at all (see docs/encryption.md's Agent section): it authenticates and works normally whenever the vault is already unlocked by someone else, but cannot unlock it itself. A tool call that needs decrypted content while the vault is locked fails with a clear "Bank is locked" error either way.
- **An encrypted node (2.6.0, `docs/sealed-database.md`).** A node whose database is encrypted and closed has nothing to read until a door opens it. A request to `/mcp` is answered with a JSON-RPC error whose message reads "This node's database is encrypted and closed: unlock it first. (vault_sealed)", after the agent's key has had its chance: the bearer token of an agent owned by a superadmin is itself a door, so the first request with such a key opens the database (a key that was revoked is refused and the database closes again), exactly as it unlocks a plain node. An ordinary user's agent cannot open a closed encrypted node; it works once someone else has unlocked it. Nothing about the tools or their arguments changes.

### What metadata encryption changes for agents (2.6.0)

Nothing about the tools, the addresses or the keys changes, and an agent never takes part in the switch itself —
activation is a superadmin's human action and an agent key is refused there. Two moments an agent can notice:

- **A write refused for a short window during a key rotation.** On an activated mesh the metadata key rotates with
  every DEK rotation, and while the new key is being published (the rotation's final "Completing" step, normally
  seconds) writing new sealed content is refused with `metadata_key_publish_pending` (`Retry-After: 60`). An MCP tool
  surfaces the same text as its error; the agent should simply retry a minute later.
- **A locked node that has been receiving traffic.** While sealed events wait to be applied (the "N changes wait for
  unlock" state), node-administration operations are refused with 409 — an agent holding a superadmin key cannot
  start a compaction or a DEK rotation either until the node is unlocked and has caught up. Reading and writing
  content is unaffected once the vault is unlocked.

After activation an agent's own reads and writes look exactly as before: a full node it talks to decrypts and
re-encrypts transparently. What changes is what everyone *else* can see — the sync stream and blind copies no longer
carry titles ([sync.md](sync.md#metadata-encryption-protocol-4)).

### What a sealed node means for agents (2.6.0)

"Encrypt this node" (2.6.0) can leave a node **closed** — after a restart with no auto-unlock option enabled, until
an administrator signs in. While it is closed the MCP endpoint still answers, but only the relay works: every tool
that reads or writes content fails with a `vault_sealed` error (the HTTP API answers 503 with the same code). The
node keeps receiving its peers' changes meanwhile and applies them at the unlock; an agent holding a superadmin key
cannot start a rotation, a restore or a compaction on a closed node either — run those after the unlock. Two things
to know:

- **A superadmin-owned agent key opens the node.** It carries the wrapped master key, so the first request it makes
  unlocks the sealed vault exactly as it unlocked a merely-locked one before — including right after a restart, with
  no password typed anywhere. An ordinary user's agent still cannot, and a remote-account token (`bmbrt_…`) is not a
  key to the disk at all. A revoked agent's stale key is refused and the node closes again.
- **While closed, the node leaks nothing.** The sealed vault answers no metadata search, no tree, no activity log —
  there is no open key in the process. Status and health still answer.

[sealed-database.md](sealed-database.md#unlocking) has the full closed-node picture.
Nothing about the tools, the addresses or the keys changes, and agents take no part in encrypting a node.

## 7 Tool Groups

One feature deliberately has no tools here: **Dream**, the sleep-time advice pass (docs/dream.md).
Its runs, advice and settings are superadmin-only over the `/api/dream` REST group and are never
reachable over MCP — an agent cannot start a run, read advice, or apply or dismiss anything.

### bee_search, bee_search_content (BeeSearchTools.cs)
Search by title, folder names, and optionally full article body content. Does not require unlock for basic search.
- `bee_search` — `keywords: string`, `limit: int?` (default 50, at most 1000) — fast metadata search (title, folder names). Returns: `{folders: [{path, name}], articles: [{id, title, treePath}], total, limit}`
- `bee_search_content` — `keywords: string`, `mode: string?` (`hybrid` default / `keyword` / `semantic`, invalid value is an error), `limit: int?` (as above; without it the 20 best body matches are ranked) — ranked search of article bodies (BM25 + chunk-embedding semantic similarity via RRF), plus title/folder matches merged in. Requires an unlocked session; degrades to title-only search (with a `notice`) when locked or when ranked/semantic search is unavailable on this node. Returns the same shape plus `notice`.

In both, `total` is how many articles matched and `limit` how many are listed at most; `truncated: true` says some were left out (with `totalFolders` when folders were). Metadata search uses prefix matching only for stems of at least 5 characters; shorter stems expand to a bounded `OR` list of inflectional word forms from the stemmer's rule table (without prefix wildcards and without derivational endings such as `-ing` or `-est`), so inflected short words still match each other while unrelated words and folder names are excluded. Exact title matches rank first, and folder-path matches rank below title matches. In `bee_search_content`, folder access filtering widens the candidate pool (20, 200, 2,000) for both keyword and vector search before cutting to the requested limit, without exposing the count of hidden matches. While the keyword index is catching up the answer carries `pending` (how many articles) when the caller's folder rules hide nothing, or `indexBuilding: true` otherwise: matches from bodies may be missing, so "nothing found" is not yet "there is none".

### bee_list_articles, bee_get_article, bee_get_tree, bee_get_article_versions, bee_get_article_version, bee_get_article_diff, bee_get_image, bee_get_file (BeeReadTools.cs)
- `bee_list_articles` — list articles with optional path filter (`treePath: string?`) and `updatedAfter` filter. Returns: `[{id, title, treePath, status, createdAt, updatedAt, changedAt, version}]` (`version` is the same field as in `bee_get_article`). `updatedAt` is the time of the author's last edit; `changedAt` is when this node saw the article change, by its own clock, never going backwards, and later than `updatedAt` for an edit that arrived from another node. `updatedAfter` compares with `changedAt`: pass the largest `changedAt` of the previous call to get exactly what changed since, including articles written earlier elsewhere that arrived later.
- `bee_get_article` — metadata and, by default, the decrypted content (`id: Guid`, `content: bool`, default true; pass `content=false` for metadata only). Returns: `{id, title, treePath, tags, relatedCount, relatedStrength, content?, files?, createdAt, updatedAt, version, updatedBy?}`. `version` is an opaque text naming the article's current version (the web API sends the same text as the ETag), in every form of the answer, also with `content=false`: compare it with the value from an earlier call, a different value means the article was edited since, and pass it as `expectedVersion` to a write. It covers edits made here and edits that arrived from another node, also two edits that got the same number; for an article mirrored from another node (a remote account) it moves with every change the mirror applies. `updatedBy` names who made the article's last edit when this node knows it (`node name / editor`): the author on the newest row of `bee_get_article_versions`, but only while that row was saved by the last edit, which only an edit of the body made on this node does; for an article mirrored from another node, who edited it there as that node reported. The field is absent otherwise: after an edit of only the title, path or tags, after an edit that arrived from another node, and for an article not yet edited here. `relatedCount` is how many other articles the caller can see that share at least one rare tag with this one (a tag carried by more than 20 articles and more than 5% of the vault links nothing and is not counted), and `relatedStrength` is the number of rare tags shared with them in all; both are a cheap tags-only summary, the ranked list is `bee_get_related`. `files` is present only when the article has attached files, also with `content=false`: `[{mediaId, fileName, contentType, sizeBytes, kind ("image" or "attachment"), createdAt}]`, metadata only
- `bee_get_tree` — folder tree with their articles (`path: string?`). Two folders brought to one name on different devices are listed as `name` and `name (2)` (see [sync.md](sync.md#names-of-folders-and-tags))
- `bee_get_article_versions` — list version history for an article, metadata only (`id: Guid`). Returns: `[{id, versionNumber, title, treePath, createdAt, updatedBy}]`. The history also holds texts that an edit from another node took the place of, or that lost to it (see [sync.md](sync.md#texts-replaced-by-another-node)).
- `bee_get_article_version` — get decrypted content of a specific version (`id: Guid`, `versionNumber: int`). Requires unlocked session. Returns version metadata + decrypted `content`
- `bee_get_article_diff` — markdown-block diff between an article's current content and its state as of a given baseline timestamp (`id: Guid`, `baselineAt: DateTime`). Requires unlocked session.
- `bee_get_image` — get an image from an article (`id: Guid`, `maxSizeKb: int?`). Decrypts on the fly and resizes to fit within token limits. Returns image as an inline content block.
- `bee_get_file` — get a file attached to an article as the file itself (`id: Guid`, or `articleId: Guid` + `fileName: string`, never both forms; an error lists the ids when several files share the name). Images (PNG, JPEG, GIF, WEBP) come back unchanged as an inline image content block, every other file as an embedded resource (blob) with its file name and content type; nothing is converted or extracted. Same access rules as `bee_get_image`; files of a password-protected article (also for `bee_get_image`) and files above 10 MB are refused with an error. Requires unlocked session.

### bee_save_article, bee_update_article, bee_delete_article, bee_append_to_article, bee_prepend_to_article, bee_move_folder, bee_delete_folder, bee_rename_folder, bee_copy_to, bee_replace_in_article (BeeWriteTools.cs)
- `bee_save_article` — create (`title`, `treePath`, `content`, `tags?`, `requestId?`). Auto-creates missing folders in `treePath`. Warns when content exceeds 5000 characters.
- `bee_update_article` — update (`id`, optionally `title`, `treePath`, `content`, `tags`, `expectedVersion`). Omitted fields remain unchanged. One write: a version snapshot of the previous text is made only when the text changes, and a call that changes nothing writes nothing.
- `bee_delete_article` — soft delete (`id`, `confirm: bool`)
- `bee_delete_folder` — delete an empty folder (`path`, `confirm: bool`). Refuses if folder contains articles or subfolders.
- `bee_append_to_article` — append text to the end of an article without reading the full content (`id`, `text`, `expectedVersion?`, `requestId?`). Saves tokens.
- `bee_prepend_to_article` — prepend text to the beginning of an article without reading the full content. Saves tokens.
- `bee_move_folder` — move a folder (`path`, `newParentPath`)
- `bee_rename_folder` — rename a folder in place (`path`, `newName`)
- `bee_copy_to` — copy an article (or a whole folder) to another location (`sourceId`, `targetPath`); returns the new id
- `bee_replace_in_article` — find/replace exact text within one article (`id`, `search`, `replace`, `expectedVersion?`, `expectedCount?`) without resending the whole body. With `expectedCount`, any other number of matches changes nothing and the answer says how many there are. Swapping `search` and `replace` does not undo a replacement whose replacement text was already in the article; the previous text is in the version history.

**`requestId`** (optional, on `bee_save_article` and `bee_append_to_article`): an id the agent chooses for one write. A repeat with the same id within ten minutes (a retry after a timeout) writes nothing and returns the first answer; the same id with other arguments is refused. Ids are per caller, kept in memory only (a restart forgets), and only a write that happened is remembered.

**`expectedVersion`** (optional, on `bee_update_article`, `bee_replace_in_article`, `bee_append_to_article`, `bee_prepend_to_article`, `bee_add_tags`, `bee_remove_tag`): the `version` of the article as it was read. If the article has changed since, nothing is written and the answer says so, names the current version and tells to read the article again and repeat the change with it. Without the parameter the write applies to whatever is there, as before.

An article mirrored from another node is read-only for every caller. A password-protected article takes no readable text from any tool.

### bee_set_max_tokens, bee_continue (BeeSessionTools.cs)
- `bee_set_max_tokens` — set your own default token limit for MCP responses (min 1,000, default 10,000, max 100,000). A value outside that range is rejected with an error, never silently clamped. The limit is per-caller (keyed off the agent's bearer token), so raising it never affects other agents.
- `bee_continue` — read the continuation of a truncated response (`guid`, `offset`). Pass `ignoreLimit: true` to fetch all remaining content in one call instead of the next chunk, bypassing your own limit for that call only (still capped at the same hard 100,000-token ceiling). Responses are stored for 24 hours.

### bee_get_upload_script, bee_save_media, bee_delete_file (BeeUploadTools.cs)
- `bee_get_upload_script` — returns a self-contained Python script for uploading files from disk to BeeMemoryBank **without** passing content through the LLM context. Supports `create`, `update`, and `upload-media` subcommands. Uses only stdlib (no pip install required). `--client-name` is required: the name of the agent's main MCP client, reported as `clientInfo.name` (a gateway creates a new client for every new name, so never invent one). `--bearer` is optional (through a gateway the gateway supplies the credentials); `--tool-prefix` puts a gateway's server prefix in front of the tool names (e.g. `bee-memory-bank__`).
- `bee_save_media` — save a media file directly from a base64 payload (`fileName`, `contentBase64`, `articleId?`), for cases where the agent already has the content in-context (small files) rather than on disk. Capped at 20MB.
- `bee_delete_file` — delete a file of an article, an inline image or a file attachment (`id: Guid`, or `articleId: Guid` + `fileName: string`, never both forms; an error lists the ids when several files share the name; an unlinked upload is deleted by `id`). Two steps like `bee_delete_article`: without `confirm: true` it only describes the file and returns a warning. A soft delete, the same as the delete button of the web UI, and it reaches the other devices by sync. Refuses the files of a password-protected article and a folder that is read-only for the caller. When the article text still embeds the image (`![](/api/media/{id})`) the answer says the reference becomes a broken image.

### Tag tools (BeeConceptTools.cs)
- `bee_get_related` — a short ranked list of the articles related to a given article (`id: Guid`, `limit: int`, 1-20, default 7). An article is related when it shares RARE tags with the given one (each shared tag is weighed `ln((N + 1) / (df + 1))`, N active articles and df the articles with the tag; a tag on more than `max(20, 5% of N)` articles weighs nothing) and/or is close to it by meaning (the 20 nearest article vectors that stand out by a Z score of at least 2 from the article's own similarity distribution). The two parts are scaled to 0-1 by the best row of the list and combined as `0.6 * tags + 0.4 * meaning`. Rows with a total of zero are not listed; protected (second-password) articles have no vector and are never a meaning neighbour. Only articles the caller may read are listed, and the caller's folder filter is applied before the list is cut. While the vault is locked the meaning part is skipped (the vectors are derived from article bodies, the same rule as ranked search in `bee_search_content`) and the list is made of shared tags alone; the REST endpoint `GET /api/articles/{id}/related` behaves the same. Returns: `[{id, title, treePath, strength, sharedTags, reasons, possibleDuplicate}]`: `strength` is 0-100, `sharedTags` the rare tags both have (at most 3, rarest first), `reasons` one phrase per reason (`shared tag: rust`, `similar meaning: 87%`, `possible duplicate`), `possibleDuplicate` is true at 95% similarity or more
- `bee_search_by_tag` — find all articles carrying a specific tag. Returns: `[{id, title, treePath}]`
- `bee_list_tags` — list tags with optional substring or semantic filter; without a filter the busiest tags come first. Returns: `[{name, articleCount}]`
- `bee_add_tags` — add tags to an article (additive). A real change is an edit of the article like any other: it moves `updatedAt` and the article's version, writes one `article_update` event carrying the full tag set (so the tags reach the other nodes), and is refused in a read-only folder. Tags already on the article (any letter case) and repeats in the input are ignored; when nothing is new the article is left completely untouched (no event, no `updatedAt` change). Returns a text confirmation with the count of newly added tags, e.g. `Added 2 tag(s) to article 'Foo'.`
- `bee_remove_tag` — remove a specific tag from an article (case-insensitive). A real removal is an edit of the article exactly as for `bee_add_tags`; if the tag was not on the article the answer says `(no-op)` and nothing changes. The tag stays in the global vocabulary. Concurrent calls on one article are applied one after the other, so none loses another's change.
- `bee_rename_tag` — rename a tag globally (affects all articles).
- `bee_merge_tags` — merge source tag into target (source is deleted, all articles updated).
- `bee_delete_tag` — delete a tag globally (removes from all articles).

### bee_get_log (BeeAuditTools.cs)
- Query the activity log with filters: `articleId`, `eventType`, `limit` (1-200), `offset`, `cursor`. Both `articleId` and `eventType` are applied at the SQL level across one unified keyset-pagination loop. Resolves node names and article titles.
- Pagination returns `{ entries, total, offset, limit, hasMore, nextCursor }`. Pass `nextCursor` back as `cursor` when `hasMore` is `true` to continue reading older events without duplicates or skips on a live log. Cursors are opaque (AES-256-GCM under the node key, bound to the caller identity and active filters), so tampering, reusing another caller's cursor or changing filters fails closed. Raw row numbers (`sequence_num`) are never returned, so restricted callers cannot deduce hidden event counts from entries or cursors.
- Scanning is bounded at 2,000 rows per call; if the bound is reached before filling the page, `hasMore` is `true` and `nextCursor` resumes from the next older row. `offset` remains supported for backwards compatibility when `cursor` is omitted (skipping visible entries within the same per-call scan bound).
- By default returns only **article-tied** events (article_create/update/delete, comment_*, media_*) plus `folder_*` events allowed by the caller's folder scope.
- Pass `includeAdminEvents=true` to also see node-administration events (whitelist_*, hard_delete, dek_rotation_*, restore_network, snapshot_checkpoint). Honoured **only** when the caller resolves to superadmin via `CallerIdentity.Extract`; non-superadmin agents always receive the article-only view regardless of the flag, so a stolen agent token from a regular user cannot enumerate admin actions.

## Answers

- An answer that says something did not happen ("Error: ...", "Access denied: ...") is marked `isError: true`.
- JSON answers carry no indentation.

## The built-in chat

The chat's tools that MCP has too (`bee_search`, `bee_search_content`, `bee_list_articles`, `bee_get_tree`, `bee_get_article` and the five article writes) run the same code (`server/BeeMemoryBank.Api/Tools/`), with the same access rules, version check and refusals. The chat adds its confirmation of every write, and bounds what an answer puts into the model's context (about 30 KB): lists and trees are cut between items, with `total`, `truncated` and a `notice` on how to see the rest (`limit`, `offset`, `path`/`treePath`, `depth`); a long article body comes in parts (`offset`, `nextOffset`), and `bee_update_article` will not replace such a body with a shorter one (use `bee_replace_in_article` or `bee_append_to_article`). The chat has no `bee_continue`.

## Truncation (McpResponseManager)

Large responses are automatically truncated:
- If a response exceeds the caller's token limit → full content is saved to a temp file
- Plain-text responses: the first ~90% of budget is returned inline + a warning with `guid` and `offset`
- JSON responses: only a short preview is returned (truncating mid-structure would break parsing) + an envelope with `guid` and `offset: 0` — the caller must always continue from the start
- The AI agent calls `bee_continue(guid, offset)` to read the next part, or `bee_continue(guid, offset, ignoreLimit: true)` to get everything remaining in one call (capped at 100,000 tokens)
- Nothing is trimmed at a page boundary: the pieces (without the warning) add up to exactly the answer they were cut from
- Temp files are automatically deleted after 24 hours
- Token estimation: `ceil(UTF8ByteCount / 3.0)` — conservative estimate

## Files

```
server/BeeMemoryBank.Api/McpTools/
├── BeeSearchTools.cs    — bee_search, bee_search_content
├── BeeReadTools.cs      — bee_list_articles, bee_get_article, bee_get_tree,
│                          bee_get_article_versions, bee_get_article_version, bee_get_article_diff, bee_get_image,
│                          bee_get_file
├── BeeWriteTools.cs     — bee_save_article, bee_update_article, bee_delete_article,
│                          bee_delete_folder, bee_append_to_article, bee_prepend_to_article,
│                          bee_move_folder, bee_rename_folder, bee_copy_to, bee_replace_in_article
├── BeeSessionTools.cs   — bee_set_max_tokens, bee_continue
├── BeeUploadTools.cs    — bee_get_upload_script, bee_save_media, bee_delete_file
├── BeeAuditTools.cs     — bee_get_log
├── BeeConceptTools.cs   — bee_get_related, bee_search_by_tag, bee_list_tags,
│                          bee_add_tags, bee_remove_tag, bee_rename_tag,
│                          bee_merge_tags, bee_delete_tag
├── McpResponseManager.cs — truncation, pagination, temp file management
├── McpRequestMemory.cs  — the answers kept for a repeated requestId
├── McpErrorFilter.cs    — marks refusals and failures as isError
└── TokenEstimator.cs    — token estimation for truncation
```

## 34 MCP Tools

| Group | Tools |
|---|---|
| **Search** (2) | `bee_search`, `bee_search_content` |
| **Read** (8) | `bee_list_articles`, `bee_get_article`, `bee_get_tree`, `bee_get_image`, `bee_get_file`, `bee_get_article_version`, `bee_get_article_versions`, `bee_get_article_diff` |
| **Write** (10) | `bee_save_article`, `bee_update_article`, `bee_delete_article`, `bee_append_to_article`, `bee_prepend_to_article`, `bee_move_folder`, `bee_delete_folder`, `bee_copy_to`, `bee_rename_folder`, `bee_replace_in_article` |
| **Tags** (8) | `bee_get_related`, `bee_search_by_tag`, `bee_list_tags`, `bee_add_tags`, `bee_remove_tag`, `bee_rename_tag`, `bee_merge_tags`, `bee_delete_tag` |
| **Session** (2) | `bee_set_max_tokens`, `bee_continue` |
| **Upload** (3) | `bee_get_upload_script`, `bee_save_media`, `bee_delete_file` |
| **Audit** (1) | `bee_get_log` |

## Configuration Examples

### Claude Code

Add to your Claude Code MCP settings (`.claude/settings.json` or project-level):

```json
{
  "mcpServers": {
    "bee-memory-bank": {
      "type": "http",
      "url": "https://your-server.example.com/mcp",
      "headers": {
        "Authorization": "Bearer bee_xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"
      }
    }
  }
}
```

### Cursor

Add to your Cursor MCP configuration (`.cursor/mcp.json`):

```json
{
  "mcpServers": {
    "bee-memory-bank": {
      "type": "http",
      "url": "https://your-server.example.com/mcp",
      "headers": {
        "Authorization": "Bearer bee_xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"
      }
    }
  }
}
```

The Bearer token is created on your Profile page (Admin → Agents lists every user's agents and revokes them). It is shown only once — copy it when creating the agent.
