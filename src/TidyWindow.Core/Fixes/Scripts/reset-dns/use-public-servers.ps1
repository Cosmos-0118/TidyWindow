# Makes connected Wi-Fi and Ethernet adapters use Cloudflare (1.1.1.1) and Google (8.8.8.8) for DNS, after making sure those answer from here.
#use public-dns
if (usePublicDns) { exit 0 }
exit 1
