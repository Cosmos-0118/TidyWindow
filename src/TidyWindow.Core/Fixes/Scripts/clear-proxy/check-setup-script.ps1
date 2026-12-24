# Says whether the proxy setup script is the one that cannot be reached, so a proxy address that works is left alone.
#use user-proxy
if (setupScriptDead) { say 'The setup script cannot be reached, so it is removed next.'; exit 1 }
say 'The setup script is not the problem, so it is left as it is.'
exit 0
