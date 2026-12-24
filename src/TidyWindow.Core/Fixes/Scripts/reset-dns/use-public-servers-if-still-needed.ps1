# Only when website names still cannot be looked up: uses Cloudflare (1.1.1.1) and Google (8.8.8.8) for DNS, after making sure those answer from here.
#use public-dns
if ((nameResolves) -or (nameResolves 'www.cloudflare.com')) { say 'Website names are looked up again, so the DNS servers were left as they are.'; exit 0 }
if (usePublicDns) { exit 0 }
exit 1
