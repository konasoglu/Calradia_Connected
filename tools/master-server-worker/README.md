# Calradia Connected — Ücretsiz Genel Sunucu Tarayıcısı (Cloudflare Worker Master Server)

Bu klasör, **Calradia Connected** için 0 TL maliyetli (Cloudflare Free Tier: günde 100.000 istek) küresel **Genel Sunucu Tarayıcısı (Master Server)** servisini içerir.

## 30 Saniyede Yayınlama Adımları
1. [Cloudflare](https://dash.cloudflare.com/) ücretsiz hesabı açın ve bilgisayarınızda Node.js yüklü olsun.
2. Bu klasörde (`tools/master-server-worker`) terminal açın:
   ```powershell
   npx wrangler login
   npx wrangler kv namespace create SERVERS_KV
   ```
3. Çıktıdaki `id` değerini `wrangler.toml` dosyasındaki `[[kv_namespaces]]` bloğunun yorumunu kaldırarak yapıştırın ve yayınlayın:
   ```powershell
   npx wrangler deploy
   ```
4. Cloudflare size `https://calradia-connected-master.<kullanici>.workers.dev` şeklinde bir adres verecektir.
5. Bu adresi **Server Manager → Ayarlar → Genel Sunucu Tarayıcısı (Master Server URL)** alanına yapıştırmanız yeterlidir!

> **Not:** Master Server URL'si boş bırakılsa bile oyun içi **Sunucu Tarayıcısı**; **Yerel Ağ (LAN)**, **Radmin VPN**, **Steam Arkadaşları** ve **Favori / Son Sunucular** üzerinden otomatik çalışmaya devam eder.
