import logging
logging.getLogger("pypdf").setLevel(logging.CRITICAL)
logging.getLogger("pdfminer").setLevel(logging.CRITICAL)
import warnings
warnings.filterwarnings("ignore", category=UserWarning, module="openpyxl")

import requests
import csv
from io import StringIO, BytesIO
import pandas as pd
from pypdf import PdfReader
from docx import Document
from pptx import Presentation
import zipfile
import re
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
import os
from datetime import datetime, timezone, timedelta
from dotenv import load_dotenv
load_dotenv()

JST = timezone(timedelta(hours=9))
def log(msg):
    now = datetime.now(JST).strftime("[%H:%M:%S]")
    print(f"{now} {msg}")

def to_list(v):
    if not v:
        return []
    return [x.strip() for x in v.split(",") if x.strip()]

# ================================
# ✅ 設定
# ================================

tenant_id = "c7723c5b-9c2d-4e94-b989-63f25af62929"
client_id = "20220580-6299-44b4-ada6-bbd7f26b1493"
client_secret = os.getenv("CLIENT_SECRET")

site_id = "hatsuho01.sharepoint.com,d99d41e6-c53c-44cb-a3d0-249fd6080c4e,e8dc368f-a557-4864-ad0e-9b2054c36b72"
drive_id = "b!5kGd2TzFy0Sj0CSf1ggMTo823OhXpWRIrQ6bIFTDa3I2FzkOBjEeRJVG3I4vEsit"

search_url = "https://chatbot-ai-search2.search.windows.net/indexes/chatbot-index/docs/index?api-version=2021-04-30-Preview"
search_key = os.getenv("SEARCH_KEY")

GRAPH = "https://graph.microsoft.com/v1.0"

USE_ATTACHMENT = True

start_time = time.time()

# ================================
# ✅ トークン取得
# ================================
session = requests.Session()

token_url = f"https://login.microsoftonline.com/{tenant_id}/oauth2/v2.0/token"

token_res = session.post(token_url, data={
    "grant_type": "client_credentials",
    "client_id": client_id,
    "client_secret": client_secret,
    "scope": "https://graph.microsoft.com/.default"
})

access_token = token_res.json()["access_token"]

headers = {
    "Authorization": f"Bearer {access_token}"
}

log("✅ トークンOK")
# print("✅ トークンOK")

# ================================
# ✅ CSV取得
# ================================
def get_csv(path):
    url = f"{GRAPH}/sites/{site_id}/drives/{drive_id}/root:/{path}:/content"

    for i in range(5):
        try:
            res = session.get(url, headers=headers, timeout=30)
            if res.status_code == 200:
                return res.text
        except Exception as e:
            log(f"⚠ CSV取得リトライ {i+1}/5 : {e}")
            # print(f"⚠ CSV取得リトライ {i+1}/5 : {e}")
            time.sleep(2 * (i + 1))

    raise Exception("CSV取得失敗")

info_rows = list(csv.DictReader(StringIO(get_csv("1.moto/01_info.csv"))))
file_rows = list(csv.DictReader(StringIO(get_csv("1.moto/01_infoFile.csv"))))
library_rows = list(csv.DictReader(StringIO(get_csv("1.moto/02_library.csv"))))
manual_rows  = list(csv.DictReader(StringIO(get_csv("1.moto/03_manual.csv"))))


log(f"✅ 1.info記事件数: {len(info_rows)}")
log(f"✅ 1.info添付ファイル件数: {len(file_rows)}")
log(f"✅ 2.library件数: {len(library_rows)}")
log(f"✅ 3.manual件数: {len(manual_rows)}")

# ================================
# ✅ chunk分割
# ================================
def split_text(text, size=600):
    return [text[i:i+size] for i in range(0, len(text), size)]

def strip_html(text):
    if not text:
        return ""
    text = re.sub(r"<[^>]+>", "", text)
    text = re.sub(r"\s+", " ", text)
    return text.strip()

# ✅ 安全に文字列化（リストはカンマ区切り、Noneは空文字）
def safe_str(v):
    if isinstance(v, list):
        return ",".join(v)
    return v or ""

# ================================
# ✅ retry付きPOST
# ================================
def post_with_retry(url, json_data, headers, max_retry=5):
    for i in range(max_retry):
        try:
            res = session.post(
                url,
                json=json_data,
                headers=headers,
                timeout=60
            )
            return res
        except requests.exceptions.RequestException as e:
            log(f"⚠ 通信リトライ {i+1}/{max_retry} : {e}")
            time.sleep(2 * (i + 1))  # 徐々に待つ

    return None

# ================================
# ✅ 添付ファイルダウンロード
# ================================
def download_file(original_link, source_type):

    if source_type not in ["info", "library"]:
        return None

    if source_type == "info":
        path = original_link.replace(
            "collaboration/hatsuho/information",
            "1.moto/info"
        )
    elif source_type == "library":
        path = original_link        # pathをそのまま使う


    path = re.sub(r"dir_\d+/", "", path)

    url = f"{GRAPH}/sites/{site_id}/drives/{drive_id}/root:/{path}:/content"

    for i in range(5):
        try:
            res = session.get(url, headers=headers, timeout=30)
            if res.status_code == 200:
                return res.content
        except Exception as e:
            log(f"⚠ 添付リトライ {i+1}/5 : {e}")
            time.sleep(2 * (i + 1))

    return None

# ================================
# ✅ 添付ファイルからテキスト抽出
# ================================

def extract_text(file_bytes, file_name):

    name = file_name.lower()

    try:
        if name.endswith(".xlsx"):
            return pd.read_excel(BytesIO(file_bytes), engine="openpyxl").to_string()

        elif name.endswith(".xls"):
            return pd.read_excel(BytesIO(file_bytes), engine="xlrd").to_string()

        elif name.endswith(".pdf"):
            reader = PdfReader(BytesIO(file_bytes))
            return "\n".join([p.extract_text() or "" for p in reader.pages])

        elif name.endswith(".docx"):
            doc = Document(BytesIO(file_bytes))
            return "\n".join([p.text for p in doc.paragraphs])

        elif name.endswith(".pptx"):
            prs = Presentation(BytesIO(file_bytes))
            return "\n".join([
                shape.text for slide in prs.slides
                for shape in slide.shapes if hasattr(shape, "text")
            ])

        elif name.endswith(".txt"):
            try:
                return file_bytes.decode("utf-8")
            except:
                return file_bytes.decode("shift_jis", errors="ignore")

        elif name.endswith(".zip"):
            text = ""
            with zipfile.ZipFile(BytesIO(file_bytes)) as z:
                for fname in z.namelist():
                    if fname.endswith("/"):
                        continue
                    inner = extract_text(z.read(fname), fname)
                    if inner:
                        text += f"\n[ZIP:{fname}]\n{inner}"
            return text

        return ""

    except Exception as e:
        log(f"⚠ extract error: {file_name} / {e}")
        return ""

# ================================
# ✅ 添付ファイルダウンロード＋テキスト抽出＋chunk分割 並列処理
# ================================
def process_attachment(article_id, f, idx, full_link, source_type):

    file_name = f.get("content", "")
    original_link = f.get("originalLink", "")
    # source_type = f.get("sourceType", "")  そのまま使うためコメント

    # 添付ファイルダウンロード
    file_bytes = download_file(original_link, source_type)
    if not file_bytes:
        return []

    # 添付ファイルからテキスト抽出
    text = extract_text(file_bytes, file_name)

    file_name = f.get("content", "")
    desc = f.get("description", "")   # あれば

    content_parts = []

    if file_name:
        content_parts.append(file_name)

    if desc:
        content_parts.append(desc)

    if text:
        content_parts.append(text[:1000])

    # ✅ fallback（重要）
    if not content_parts:
        content_parts.append("添付ファイル（内容は直接確認してください）")

    content_text = " ".join(content_parts)

    # ✅ chunk分岐
    if text and text.strip():

        chunks = split_text(text)

        result = []

        for j, chunk in enumerate(chunks):
            result.append({
                "@search.action": "upload",
                "id": f"{article_id}_file_{idx}_{j}",
                "sourceType": source_type,
                "accessScope": "ALL",
                "allowedPublicGroups": [],
                "allowedPositions": [],
                "allowedOrgGroups": [],
                "createdDate": None,
                "lastModified": None,
                "link": full_link,
                "originalLink": full_link,
                "changeType": None,
                "title": file_name,

                # ✅ chunkを使用
                "content": f"{file_name} {chunk}",

                "isDeleted": False,
                "embeddingText": content_text
            })

        return result

    else:
        # ✅ extract失敗時（ここが重要）
        return [{
            "@search.action": "upload",
            "id": f"{article_id}_file_{idx}_0",
            "sourceType": source_type,
            "accessScope": "ALL",
            "allowedPublicGroups": [],
            "allowedPositions": [],
            "allowedOrgGroups": [],
            "createdDate": None,
            "lastModified": None,
            "link": full_link,
            "originalLink": full_link,
            "changeType": None,
            "title": file_name,

            # ✅ 統合テキスト
            "content": content_text,

            "isDeleted": False,
            "embeddingText": content_text
        }]

# ================================
# ✅ docs(JSON)作成
# ================================
docs = []
attachment_count = 0
attachment_time_start = time.time()
# -------------------------------
# ✅ １．info処理
# -------------------------------
for row in info_rows:

    article_id = row["id"]
    article_text = row.get("content", "")

    full_link = f"http://192.168.1.212/imart/collaboration/information/user/article/show/{article_id}?imui-theme-builder-module=headwithcontainer"

    # info記事 chunk分割
    for i, chunk in enumerate(split_text(article_text)):
        docs.append({
            "@search.action": "upload",
            "id": f"{article_id}_{i}",
            "sourceType": row.get("sourceType", "" ),
            "accessScope": row.get("accessScope", "" ),
            "allowedPublicGroups": to_list(row.get("allowedPublicGroups")),
            "allowedPositions": to_list(row.get("allowedPositions")),
            "allowedOrgGroups": to_list(row.get("allowedOrgGroups")),
            "createdDate": row.get("createdDate"),
            "lastModified": row.get("lastModified"),
            "link": full_link,
            "originalLink": full_link,
            "changeType": None,    
            "title": row.get("title", ""),
            "content": chunk,
            "isDeleted": False,
            "embeddingText": article_text[:1000]
        })

    # 添付ファイル処理（並列）
    if USE_ATTACHMENT:

        attachments = [f for f in file_rows if f["title"] == article_id]
        attachment_count += len(attachments)

        # 並列実行
        with ThreadPoolExecutor(max_workers=10) as executor:

            futures = [
                # 添付ファイルダウンロード＋テキスト抽出＋chunk分割 並列処理
                executor.submit(process_attachment, article_id, f, idx, full_link, "info")
                for idx, f in enumerate(attachments)
            ]

            for future in as_completed(futures):
                try:
                    docs.extend(future.result())
                except Exception as e:
                    log(f"⚠ 添付エラー: {e}")

attachment_time = time.time() - attachment_time_start

info_doc_count = len([
    d for d in docs if d["sourceType"] == "info"
])

log(f"✅ 1.info docs(JSON)生成件数: {info_doc_count}")
log(f"✅ 1.info 元件数: {len(info_rows)}")
log(f"✅ 1.info 添付件数: {attachment_count}")

# -------------------------------
# ✅ ２．library処理
# -------------------------------
library_time_start = time.time() 

for row in library_rows:

    # 添付ファイル（library本体）を取得してchunk化
    folder = row.get("originalLink", "")
    file_name = row.get("title", "")

    folder = folder.replace("\\", "/")

    if not folder.startswith("/"):
        folder = "/" + folder

    path = f"1.moto/library{folder}/{file_name}"

    file_bytes = download_file(path, "library")

    if file_bytes:
            pass
#            log(f"✅ library取得成功: {path}")
    else:
        log(f"❌ library取得失敗: {path}")


    if file_bytes:
        text = extract_text(file_bytes, row.get("title", ""))

        if text:
            chunks = split_text(text)

            for j, chunk in enumerate(chunks):
                title = row.get("title", "") 
                docs.append({
                    "@search.action": "upload",
                    "id": f"libfile-{row['id']}-{j}",
                    "sourceType": "library",
                    "accessScope": row.get("accessScope", "ALL"),
                    "allowedPublicGroups": [],
                    "allowedPositions": [],
                    "allowedOrgGroups": [],
                    "title": row.get("title", ""),
                    "content": f"{title} {title} {chunk}",  # 目立たせる
                    "link": f"http://192.168.1.212/imart/collaboration/filelibrary/user/file/list/download/{row['id']}",
                    "originalLink": row.get("originalLink", ""),
                    "createdDate": row.get("createdDate", ""),
                    "lastModified": row.get("lastModified", ""),
                    "isDeleted": False,
                    "embeddingText": text[:1000]
                })

    # 2.libraryの本文は、originalLink + title + titleのドットをスペースに置換したものを結合して作成
    base_text = f"{row.get('originalLink','')} {row.get('title','')} {row.get('title','').replace('.',' ')}"

    chunks = split_text(base_text, 300)

    for i, c in enumerate(chunks):
        title = row.get("title", "") 
        docs.append({
            "@search.action": "upload",
            "id": f"lib-{row['id']}-{i}",
            "sourceType": "library_meta",
            "accessScope": row.get("accessScope", "ALL"),
            "allowedPublicGroups": [],
            "allowedPositions": [],
            "allowedOrgGroups": [],
            "title": row.get("title", ""),
            "content": f"{title} {title} {c}",  # 目立たせる
            "link": f"http://192.168.1.212/imart/collaboration/filelibrary/user/file/list/download/{row['id']}",
            "originalLink": row.get("originalLink", ""),
            "isDeleted": False,
            "createdDate": row.get("createdDate", ""),
            "lastModified": row.get("lastModified", "")
        })

library_doc_count = len([
    d for d in docs if d["sourceType"] == "library"
])

log(f"✅ 2.library 元件数: {len(library_rows)}")
log(f"✅ 2.library docs生成件数: {library_doc_count}")
library_time = time.time() - library_time_start

# -------------------------------
# ✅ ３．manual処理
# -------------------------------
manual_time_start = time.time()

for row in manual_rows:

    clean_text = strip_html(row.get("content", ""))

    chunks = split_text(clean_text, 500)

    for i, c in enumerate(chunks):
        docs.append({
            "@search.action": "upload",
            "id": f"manual-{row['id']}-{i}",
            "content": c,
            "sourceType": "manual",
            "accessScope": row.get("accessScope", "ALL"),
            "allowedPublicGroups": [],
            "allowedPositions": [],
            "allowedOrgGroups": [],
            "title": row.get("title", ""),
            "originalLink": row.get("originalLink", ""),
            "link": row.get("originalLink", ""),
            "isDeleted": False,
            "lastModified": row.get("lastModified", "")
        })

manual_doc_count = len([
    d for d in docs if d["sourceType"] == "manual"
])
manual_time = time.time() - manual_time_start

log(f"✅ 3.manual 元件数: {len(manual_rows)}")
log(f"✅ 3.manual chunk生成件数: {manual_doc_count}")

# ================================
# ✅ AI Search登録
# ================================
log(f"🚀 Index登録開始: total docs={len(docs)}")

headers_search = {
    "Content-Type": "application/json",
    "api-key": search_key
}

batch_size = 100
total_success = 0
total_fail = 0

for i in range(0, len(docs), batch_size):
    batch = docs[i:i+batch_size]

    if i % 1000 == 0:
        log(f"📦 batch {i} ～ {i+len(batch)}")

    res = post_with_retry(
        search_url,
        {"value": batch},
        headers=headers_search
    )

    if res is None:
        log("❌ 完全失敗")
        total_fail += len(batch)
        continue

    # log(f"batch {i} status: {res.status_code}")

    if res.status_code != 200:
        log(f"❌ batch {i} error: status={res.status_code}, body={res.text[:300]}")
        total_fail += len(batch)
        continue

    try:
        result = res.json()
    except Exception as e:
        log(f"⚠ JSONパース失敗: {e}")
        total_fail += len(batch)
        continue

    time.sleep(0.2)

    success = sum(1 for r in result.get("value", []) if r.get("status"))
    fail = len(result.get("value", [])) - success

    total_success += success
    total_fail += fail

log(f"✅ AI Search登録成功: {total_success}")
log(f"❌ AI Search登録失敗: {total_fail}")

# ================================
# ✅ 時間
# ================================

log(f"⏱ info処理取得時間（本文＋添付）: {attachment_time:.2f} 秒")
log(f"⏱ library処理時間: {library_time:.2f} 秒")
log(f"⏱ manual処理時間: {manual_time:.2f} 秒")
log(f"⏱ 全体処理時間: {time.time() - start_time:.2f} 秒")