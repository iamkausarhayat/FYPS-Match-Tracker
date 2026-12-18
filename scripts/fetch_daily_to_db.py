"""
Daily FYP importer: fetches new projects from DSpace repositories and
inserts them straight into the online SQL Server database (route B).

Required environment variable:
    DB_CONN_STR  - full ODBC connection string (kept in GitHub Secrets)

Optional:
    DAILY_COUNT  - how many new projects to add per run (default 10)
"""
import hashlib
import os
import re
import sys
from datetime import datetime, timezone

import pyodbc
import requests

DAILY_COUNT = int(os.environ.get("DAILY_COUNT", "10"))
PAGE_SIZE = 50          # items requested per API page
MAX_PAGES = 8           # safety limit: pages per keyword search
MIN_ABSTRACT_LEN = 40   # same rule as the app: shorter = TitleOnly
HEADERS = {"User-Agent": "FypTracker-bot/1.0 (student project)", "Accept": "application/json"}

# --- Relevance filter: keep only computing / IT projects, skip internship reports, nutrition papers, etc. ---
# The bot searches the repositories with these keywords (a different group on every run) instead of reading everything.
SEARCH_QUERIES = [
    "android application", "web application", "mobile app", "management system", "machine learning",
    "deep learning", "artificial intelligence", "image processing", "database system", "internet of things",
    "blockchain", "cyber security", "chatbot", "e-commerce", "recommendation system", "data mining",
    "natural language processing", "face recognition", "cloud computing", "software engineering",
]
QUERIES_PER_RUN = 4     # how many keyword searches run side by side per university (one item is taken from each in turn)
MIN_KEYWORD_HITS = 2    # an item needs at least this many different computing words in title + abstract

COMPUTING_WORDS = [
    "software", "application", "android", "ios", "website", "web based", "web-based", "mobile app", "mobile application",
    "machine learning", "deep learning", "neural network", "artificial intelligence", "algorithm", "database",
    "iot", "internet of things", "cloud", "blockchain", "cyber", "classification", "prediction", "detection",
    "recognition", "data mining", "data science", "nlp", "natural language", "chatbot", "e-commerce", "portal",
    "framework", "programming", "computer", "embedded", "sensor", "automation", "recommendation", "information system",
    "management system", "user interface", "server", "network", "python", "java", "php", "asp.net", "sql", "api",
    "dataset", "model", "gui", "online", "digital", "smart",
]
COMPUTING_RE = re.compile(r"\b(" + "|".join(re.escape(w) for w in COMPUTING_WORDS) + r")\b", re.I)

BAD_TITLE_RE = re.compile(
    r"internship report|in partial fulfil|annual report|table of contents|^contents$|^abstract$|^acknowledg|"
    r"^report on\b|^front page|^cover page|^title page|^declaration|^certificate",
    re.I,
)


def is_relevant(title, abstract):
    """True if the item looks like a computing project (not an internship report, a nutrition paper, ...)."""
    if BAD_TITLE_RE.search(title.strip()):
        return False
    hits = {m.group(1).lower() for m in COMPUTING_RE.finditer(f"{title} {abstract}")}
    return len(hits) >= MIN_KEYWORD_HITS


def queries_for_this_run(uni_index=0):
    """A different group of keywords for every 6-hour window and every university,
    so that the stored projects cover many topics (not only one)."""
    now = datetime.now(timezone.utc)
    window = now.timetuple().tm_yday * 4 + now.hour // 6
    start = (window * 2 + uni_index * 7) % len(SEARCH_QUERIES)
    return [SEARCH_QUERIES[(start + i) % len(SEARCH_QUERIES)] for i in range(QUERIES_PER_RUN)]


def normalize(value):
    """Same normalisation as ContentHasher.cs (letters/digits, lower case, single spaces)."""
    out = []
    for ch in value or "":
        if ch.isalnum():
            out.append(ch.lower())
        elif out and out[-1] != " ":
            out.append(" ")
    return "".join(out).strip()


def content_hash(title, description):
    raw = normalize(title) + "|" + normalize(description)
    return hashlib.sha256(raw.encode("utf-8")).hexdigest().upper()


def cut(text, n):
    return text if len(text) <= n else text[:n]


def meta_values(item, key):
    values = item.get("metadata", {}).get(key, [])
    return [v.get("value", "").strip() for v in values if v.get("value", "").strip()]


def fetch_page(api_base, query, page):
    url = f"{api_base.rstrip('/')}/api/discover/search/objects"
    params = {"query": query, "size": PAGE_SIZE, "page": page}
    resp = requests.get(url, params=params, headers=HEADERS, timeout=30)
    resp.raise_for_status()
    objects = resp.json()["_embedded"]["searchResult"]["_embedded"]["objects"]
    return [o["_embedded"]["indexableObject"] for o in objects if "_embedded" in o]


def to_row(uni, item):
    """Convert a DSpace item to a database row (same rules as LiveSearchService.cs). None = skip."""
    title = re.sub(r"\s+", " ", (meta_values(item, "dc.title") or [item.get("name", "")])[0]).strip()
    if len(title) < 5:
        return None
    title = cut(title, 300)

    year_match = re.search(r"(19|20)\d{2}", (meta_values(item, "dc.date.issued") or [""])[0])
    if not year_match or not (1990 <= int(year_match.group()) <= 2035):
        return None

    abstract = cut((meta_values(item, "dc.description.abstract") or [""])[0], 4000)
    if len(abstract) < MIN_ABSTRACT_LEN:
        return None   # skip title-only projects: they give weak matches

    supervisor = ""
    for line in meta_values(item, "dc.description"):
        m = re.search(r"Supervis(?:ed|or)\s*(?:by)?\s*[:\-]\s*([^\r\n;]+)", line, re.I)
        if m:
            supervisor = cut(m.group(1).strip().rstrip("."), 100)
            break

    authors = "; ".join(
        a for a in (re.sub(r"\s*\([^)]*\)\s*", " ", x).strip() for x in meta_values(item, "dc.contributor.author")) if a
    )
    area = next((s for s in meta_values(item, "dc.subject")
                 if not re.search(r"\b(thesis|dissertation|project|bs|ms|mphil|phd)\b", s, re.I)), None)

    site = (uni["website"] or re.sub(r"/server$", "", uni["api_base"].rstrip("/"))).rstrip("/")
    uuid = item.get("uuid") or item.get("id")
    now = datetime.now(timezone.utc).replace(tzinfo=None)

    return {
        "Title": title, "Description": abstract, "SupervisorName": supervisor, "Year": int(year_match.group()),
        "CreatedAt": now, "SourceUrl": cut(f"{site}/items/{uuid}", 500), "ExternalId": cut(uuid, 100),
        "AuthorsText": cut(authors, 300) if authors else None,
        "Area": cut(area.strip(), 100) if area else None,
        "DataQuality": "Full", "ContentHash": content_hash(title, abstract), "LastFetchedAt": now,
        "UniversityId": uni["id"],
    }


INSERT_SQL = """
INSERT INTO dbo.FypProjects
 (Title, Description, SupervisorName, [Year], CreatedAt, EmbeddingJson, EmbeddingModel, SourceUrl, ExternalId,
  AuthorsText, Area, DataQuality, ContentHash, LastFetchedAt, IsAward, AwardText, DepartmentId, UniversityId)
VALUES (?, ?, ?, ?, ?, NULL, NULL, ?, ?, ?, ?, ?, ?, ?, 0, NULL, ?, ?)
"""


def candidates(uni, query):
    """Yield the DSpace items of one keyword search, page after page."""
    for page in range(MAX_PAGES):
        items = fetch_page(uni["api_base"], query, page)
        if not items:
            return
        for item in items:
            yield item


def collect(uni, queries, quota, known_ids, known_hashes, save_row):
    """Round-robin: take ONE new relevant project from each keyword in turn until the quota is full.
    This way 5 projects come from 5 different topics instead of 5 times the same topic.
    Returns (added, skipped)."""
    added = skipped = 0
    streams = [candidates(uni, q) for q in queries]
    while streams and added < quota:
        for stream in list(streams):
            if added >= quota:
                break
            for item in stream:
                row = to_row(uni, item)
                if row is None or row["ExternalId"] in known_ids or row["ContentHash"] in known_hashes:
                    continue
                if not is_relevant(row["Title"], row["Description"]):
                    skipped += 1
                    continue
                save_row(row)
                known_ids.add(row["ExternalId"])
                known_hashes.add(row["ContentHash"])
                added += 1
                break              # one item taken: go to the next keyword
            else:
                streams.remove(stream)   # this keyword has no more new items
    return added, skipped


def connect():
    """Connect to SQL Server. If the TLS certificate is rejected, retry once with TrustServerCertificate=yes."""
    conn_str = os.environ["DB_CONN_STR"]
    try:
        return pyodbc.connect(conn_str, timeout=30)
    except pyodbc.Error as ex:
        text = str(ex).lower()
        if "certificate" in text or "ssl" in text:
            print("TLS certificate was not trusted. Retrying with TrustServerCertificate=yes ...")
            if not conn_str.rstrip().endswith(";"):
                conn_str += ";"
            return pyodbc.connect(conn_str + "TrustServerCertificate=yes", timeout=30)
        raise


def main():
    conn = connect()
    cur = conn.cursor()

    cur.execute("SELECT TOP 1 Id FROM dbo.Departments WHERE Name = ?", "Other / Not specified")
    dept_id = cur.fetchone()[0]

    cur.execute("SELECT Id, ShortName, Website, ApiBaseUrl FROM dbo.Universities "
                "WHERE SourceType = 'DSpace' AND ApiBaseUrl IS NOT NULL ORDER BY Id")
    unis = [{"id": r[0], "name": r[1], "website": r[2], "api_base": r[3]} for r in cur.fetchall()]
    if not unis:
        print("No DSpace universities found in the database.")
        return

    # Split the daily quota between universities (e.g. 10 over 3 = 4, 3, 3)
    quotas = [DAILY_COUNT // len(unis) + (1 if i < DAILY_COUNT % len(unis) else 0) for i in range(len(unis))]
    total_added = 0

    for index, (uni, quota) in enumerate(zip(unis, quotas)):
        cur.execute("SELECT ExternalId, ContentHash FROM dbo.FypProjects WHERE UniversityId = ?", uni["id"])
        known_ids, known_hashes = set(), set()
        for ext, h in cur.fetchall():
            if ext:
                known_ids.add(ext)
            if h:
                known_hashes.add(h)

        def save_row(row):
            cur.execute(INSERT_SQL, row["Title"], row["Description"], row["SupervisorName"], row["Year"],
                        row["CreatedAt"], row["SourceUrl"], row["ExternalId"], row["AuthorsText"],
                        row["Area"], row["DataQuality"], row["ContentHash"], row["LastFetchedAt"],
                        dept_id, row["UniversityId"])

        queries = queries_for_this_run(index)
        try:
            added, skipped = collect(uni, queries, quota, known_ids, known_hashes, save_row)
            conn.commit()
        except Exception as ex:   # one university failing must not stop the others
            conn.rollback()
            print(f"[{uni['name']}] failed: {ex}", file=sys.stderr)
            continue

        print(f"[{uni['name']}] added {added} of {quota} (skipped {skipped} not-computing items) keywords: {', '.join(queries)}")
        total_added += added

    print(f"Total added today: {total_added}")


if __name__ == "__main__":
    main()