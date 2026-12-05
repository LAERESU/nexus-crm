# E4 · Task Management

Tujuan epic: anggota proyek mengelola tugas lewat kanban, dengan assignee, komentar, lampiran, dan checklist.
Referensi utama: `ARCHITECTURE.md` A.2 (contoh alur assign), B.4, C.2 (TSK_SCHEMA), C.4, C.5, D.3–D.6, E.4–E.5.

---

### NX-032 · Schema & CRUD tugas + subtask
- **Sprint:** 5 · **SP:** 8 · **Bergantung pada:** NX-028
- **Langkah:**
  1. Migrasi `db/tsk/V2__tasks.sql`: `TASKS` (DDL ARCHITECTURE C.4), `TASK_ASSIGNEES`, index `IX_TASKS_TNT_PRJ_STATUS`, `IX_TASK_ASSIGNEES_USER`.
  2. Read model `PROJECT_REF` dan `PROJECT_MEMBER_REF` diisi dari event proyek.
  3. Domain `TaskItem` (ARCHITECTURE D.3) dengan subtask via `PARENT_TASK_ID` (maksimum 1 tingkat).
  4. Endpoint create, get, update (If-Match), delete (soft), list dengan filter `projectId`, `assigneeId`, `status`, `due_before`, paging.
  5. Tugas pada proyek yang diarsipkan menjadi read-only (consumer `ProjectArchived`).
- **Acceptance criteria:**
  - [x] Hanya anggota proyek yang bisa membuat/melihat tugas proyek itu.
  - [x] Subtask dari subtask ditolak.
  - [x] Query list memakai index (cek `EXPLAIN PLAN`).
- **Catatan:** `PROJECT_ID`/`REPORTER_ID`/`USER_ID` menyimpan ID publik dari service lain (bukan NUMBER seperti DDL contoh ARCHITECTURE C.4). Pengamat proyek hanya bisa melihat tugas; admin tenant/auditor (`project.all.read`) melihat semua (ADR-0011). Proyek yang belum dikenal read model dijawab 404 (fallback HTTP ke Project Service menyusul di NX-034). Menghapus tugas ikut menghapus subtask-nya (soft delete). Filter `dueBefore` inklusif. Event tugas tersimpan di outbox tetapi belum dipublikasikan (belum ada consumer).

---

### NX-033 · State machine status + riwayat
- **Sprint:** 5 · **SP:** 5 · **Bergantung pada:** NX-032
- **Langkah:**
  1. Value object `TaskStatus` dengan transisi yang diizinkan: `TODO→IN_PROGRESS→IN_REVIEW→DONE`, semua status aktif ↔ `BLOCKED`, aktif → `CANCELLED`, `DONE→IN_PROGRESS` (reopen).
  2. `PATCH /tasks/{id}/status`, tabel `TASK_STATUS_HISTORY`, isi `COMPLETED_AT`.
  3. Event `TaskStatusChanged`.
- **Acceptance criteria:**
  - [x] Transisi tidak valid → 422 dengan pesan jelas.
  - [x] Setiap perubahan status tercatat di riwayat.
  - [x] Unit test mencakup semua transisi.
- **Catatan:** aturan transisi ada di `TaskStatusRules` (enum `TaskItemStatus`, bukan value object `TaskStatus`, agar tidak bentrok dengan `System.Threading.Tasks.TaskStatus`). `BLOCKED` hanya bisa kembali ke status sebelum diblokir (kolom `BLOCKED_FROM_STATUS`), agar tidak bisa dipakai melompati alur; `BLOCKED` dan status aktif bisa dibatalkan; `CANCELLED` final; `IN_REVIEW → IN_PROGRESS` (revisi) belum diizinkan karena tidak ada di daftar story. Status yang sama dianggap tidak berubah (tanpa riwayat). Header `If-Match` opsional untuk endpoint status. Belum ada endpoint baca riwayat. Event `TaskStatusChanged` dipublikasikan lewat relay outbox (status huruf kecil seperti API); event tugas lain belum punya kontrak. Partisi `TASK_STATUS_HISTORY` per kuartal (ARCHITECTURE C.6) belum dibuat.

---

### NX-034 · Assignee + validasi keanggotaan
- **Sprint:** 5 · **SP:** 5 · **Bergantung pada:** NX-032
- **Langkah:** `PUT /tasks/{id}/assignees` (maks 20), validasi lewat read model dengan fallback HTTP ke Project Service (Polly: timeout 2 detik, retry 2, circuit breaker); event `TaskAssigned`.
- **Acceptance criteria:**
  - [x] Menugaskan bukan anggota proyek → 422.
  - [x] Jika Project Service mati, validasi tetap jalan dari read model.
- **Catatan:** `PUT` mengganti seluruh daftar (kosong = lepas semua) dan wajib `If-Match`. Pengamat proyek juga ditolak (422). Hanya user yang baru ditugaskan yang divalidasi. Read model dipakai lebih dulu; Project Service (`GET /projects/{id}/members`, token user diteruskan) hanya ditanya untuk user yang belum tercatat. Polly lewat paket `Microsoft.Extensions.Http.Resilience` (timeout 2 detik per percobaan, retry 2, circuit breaker). Event `TaskAssigned` dan `TaskUnassigned` dipublikasikan. Field `userIds` wajib (tanpa field → 400). Jawaban Project Service yang ditolak, rusak, atau terpotong (> 5.000 anggota) juga kembali ke read model; anggota nonaktif ditolak. Fallback HTTP untuk proyek yang belum dikenal read model belum dibuat (masih 404).

---

### NX-035 · Komentar tugas
- **Sprint:** 5 · **SP:** 3 · **Bergantung pada:** NX-032
- **Langkah:** tabel `TASK_COMMENTS`, endpoint list/create, edit/hapus hanya oleh penulis dalam 15 menit; sanitasi teks; event `TaskCommented`.
- **Acceptance criteria:**
  - [x] Komentar berisi skrip HTML tersimpan sebagai teks aman.
- **Catatan:** komentar adalah teks biasa: blok `script`/`style`/`iframe`/`object`/`embed`, komentar HTML, dan semua tag dibuang berulang saat disimpan; `<` yang masih bisa membuka tag diberi spasi; penanda arah teks dan karakter lebar nol dibuang (teks seperti `a < b` tetap). Maksimal 5.000 karakter. Menulis memakai permission `task.update` (belum ada `task.comment`); pengamat hanya membaca; proyek arsip tidak bisa dikomentari. Edit/hapus hanya penulis dalam 15 menit sejak `POSTED_AT`, wajib `If-Match`. Event `TaskCommented` (tanpa isi komentar), `TaskCommentEdited`, dan `TaskCommentDeleted`.

---

### NX-036 · Lampiran tugas
- **Sprint:** 5 · **SP:** 5 · **Bergantung pada:** NX-032, NX-005 (MinIO)
- **Langkah:** upload multipart ke MinIO dengan nama acak, metadata di `TASK_ATTACHMENTS`; batas 20 MB; validasi magic bytes untuk tipe yang diizinkan (pdf, docx, xlsx, png, jpg); unduh lewat presigned URL 5 menit; rate limit policy `upload`.
- **Acceptance criteria:**
  - [x] File > 20 MB atau tipe palsu (ekstensi .pdf berisi .exe) ditolak.
  - [x] URL unduh kedaluwarsa setelah 5 menit.
- **Catatan:** object storage S3-compatible lewat AWSSDK.S3; lokal RustFS (ADR-0005), produksi MinIO/S3 lewat konfigurasi (ADR-0013, D6 di PLANNING diisi). Bucket hanya dibuat bila belum ada dan `CreateBucketIfMissing` aktif. Tipe ditentukan dari magic bytes dan harus cocok dengan ekstensi; docx/xlsx dicek isi arsipnya. Kunci storage acak per tenant; file dihapus bila pencatatan gagal. Rate limit `upload` sudah diterapkan di API Gateway untuk request multipart. URL unduh memakai `Storage:S3:PublicUrl` (tanda tangan terikat host). Kedaluwarsa diuji dengan URL berumur 5 detik pada storage yang sama, dan URL endpoint dicek berisi `X-Amz-Expires=300`. Pemindaian antivirus (CONTEXT.md bagian 8) dan hapus lampiran belum dibuat.

---

### NX-037 · Checklist tugas
- **Sprint:** 5 · **SP:** 3 · **Bergantung pada:** NX-032
- **Langkah:** tabel `TASK_CHECKLIST_ITEMS` (kolom `SOP_STEP_ID` nullable disiapkan untuk NX-054); endpoint tambah, centang, urutkan ulang, hapus.
- **Acceptance criteria:**
  - [x] Urutan item bertahan setelah reload.
  - [x] Item yang dicentang mencatat `DONE_BY` dan `DONE_AT`.
- **Catatan:** checklist bagian dari aggregate tugas (maks 100 item, teks maks 500 karakter, disanitasi); setiap perubahan menaikkan versi tugas (ETag response = versi tugas); `If-Match` wajib untuk urutan ulang, opsional untuk tambah/centang/hapus. Urutan 1..n dirapatkan saat hapus; `PUT /checklist/order` wajib memuat semua item (selain itu 422). Batal centang mengosongkan `DONE_BY`/`DONE_AT` (dijaga CHECK constraint). `SOP_STEP_ID` berisi ID publik langkah SOP (RAW(16)). Event `TaskChecklistChanged` (added/checked/unchecked/reordered/removed). NX-054 wajib memuat tugas lewat `FindWithChecklistAsync` sebelum menambah item.

---

### NX-038 · Kanban board
- **Sprint:** 5 · **SP:** 8 · **Bergantung pada:** NX-033, NX-031
- **Langkah:**
  1. Endpoint board `GET /tasks?projectId=&size=500` dengan cache `tnt:{t}:board:{projectId}` 30 detik.
  2. `TaskBoardPage` dengan dnd-kit, kolom per status, kartu `TaskCard` (judul, prioritas, due date, avatar assignee).
  3. Drag antar kolom memanggil `PATCH status` dengan optimistic update dan rollback saat gagal (ARCHITECTURE E.5).
  4. Filter assignee/prioritas; tampilan list sebagai alternatif.
- **Acceptance criteria:**
  - [ ] Drag ke kolom yang transisinya tidak valid dibatalkan dengan pesan.
  - [ ] Board 300 tugas tetap responsif (< 1 detik render awal).

---

### NX-039 · Drawer detail tugas
- **Sprint:** 5 · **SP:** 5 · **Bergantung pada:** NX-034..NX-038
- **Langkah:** `TaskDrawer` berisi edit judul/deskripsi/prioritas/due date, assignee, checklist, komentar, lampiran, dan riwayat status; URL `?task=<id>` agar bisa dibagikan.
- **Acceptance criteria:**
  - [ ] Membuka URL dengan `?task=` langsung menampilkan drawer tugas tersebut.

---

### NX-040 · Halaman "Tugas saya"
- **Sprint:** 5 · **SP:** 3 · **Bergantung pada:** NX-034
- **Langkah:** endpoint `GET /tasks/my?status=` (cache 1 menit), halaman dengan grup Terlambat / Hari ini / Minggu ini / Nanti.
- **Acceptance criteria:**
  - [ ] Hanya tugas yang ditugaskan ke user login yang tampil, lintas proyek.
