# Says whether the proxy typed in Settings is the one that is dead, so a setup script that works is left alone.
#use user-proxy
if (manualProxyDead) { say 'The proxy address is dead, so it is turned off next.'; exit 1 }
say 'The proxy address is not the problem, so it is left as it is.'
exit 0
