# ADR-0013: Object Storage Lampiran lewat API S3-compatible

- **Status:** Diterima
- **Tanggal:** 2026-12-05
- **Menjawab:** keputusan D6 di `docs/PLANNING.md`; melanjutkan ADR-0005

## Konteks

NX-036 (lampiran tugas) membutuhkan object storage. ADR-0005 memakai RustFS di lingkungan lokal karena image MinIO tidak lagi publik, tetapi pilihan produksi (D6) masih terbuka. Tim memilih MinIO, sedangkan lokal harus tetap RustFS.

## Keputusan

- Semua service berbicara dengan object storage lewat **API S3** memakai paket **AWSSDK.S3** (`ForcePathStyle`), di balik port `IFileStorage` di layer Application.
- Lokal dan tes integrasi: RustFS (ADR-0005). Produksi: storage S3-compatible apa pun (MinIO berlisensi, AWS S3, dsb.) cukup dengan konfigurasi `Storage:S3` (`ServiceUrl`, `PublicUrl`, kredensial, `Bucket`).
- Bucket disiapkan saat provisioning. Pembuatan otomatis hanya bila `Storage:S3:CreateBucketIfMissing` true (bawaan untuk lokal); bila bucket sudah ada tidak ada panggilan `CreateBucket`, sehingga kredensial produksi tidak butuh izin itu.
- Unduhan lewat presigned URL berumur pendek; `PublicUrl` dipakai untuk menandatangani URL yang dibuka browser karena tanda tangan terikat host.

## Konsekuensi

- Pindah vendor S3-compatible tidak mengubah kode. Azure Blob butuh adaptor `IFileStorage` baru.
- AWSSDK.S3 menjadi dependency Task Service (dan service lain yang kelak menyimpan file).
- Pemindaian antivirus (CONTEXT.md bagian 8) belum termasuk; direncanakan sebagai langkah karantina sebelum file bisa diunduh.
