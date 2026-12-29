import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const search = readFileSync(join(root, 'Search.html'), 'utf8');
const details = readFileSync(join(root, 'Reviews.html'), 'utf8');
const parser = readFileSync(join(root, 'azure-app/PrehrajtoProxy/Meta/CsfdClient.cs'), 'utf8');

test('ČSFD search fixture retains the film result markup used by the parser', () => {
    const articles = [...search.matchAll(/<article\b[^>]*class="[^"]*article-poster-50[^"]*"/gi)];
    assert.ok(articles.length >= 10, `expected multiple search results, got ${articles.length}`);
    assert.match(search, /href="\/film\/197182-harry-potter-a-fenixuv-rad\/prehled\//);
    assert.match(search, /title="Harry Potter a Fénixův řád"/);
    assert.match(search, /srcset="[^"]*image\.pmgstatic\.com[^"]*/);
    assert.match(search, /data-autocomplete-url="\/api\/search\/autocomplete\//);
});

test('ČSFD detail fixture retains the metadata fields used by the parser', () => {
    assert.match(details, /<link rel="canonical" href="https:\/\/www\.csfd\.cz\/film\/197182-/);
    assert.match(details, /class="film-header-name"/);
    assert.match(details, /class="film-rating-average"/);
    assert.match(details, /class="mobile-film-count"/);
    assert.match(details, /class="film-posters"/);
    assert.match(details, /class="genres"/);
    assert.match(details, /id="creators"/);
    assert.match(details, /class="[^"]*box-video-preview[^"]*"/);
    assert.match(details, /<h4>Režie:<\/h4>/);
    assert.match(details, /<h4>Hrají:<\/h4>/);
});

test('C# parser uses verified selectors and never retries anti-bot or 429 responses', () => {
    for (const selector of ['article-poster-50', 'film-header-name', 'film-rating-average', 'mobile-film-count', 'film-posters', 'genres', "id='creators'", 'box-video-preview']) {
        assert.ok(parser.includes(selector), `missing parser selector: ${selector}`);
    }
    assert.ok(parser.includes("//*[@id='creators']/div[.//h4]"), 'creator groups must be direct children, not the whole creator container');
    assert.match(parser, /HttpStatusCode\.TooManyRequests/);
    assert.match(parser, /ChallengePattern/);
    assert.match(parser, /not retrying/i);
});
