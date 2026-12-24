# Tells whether Windows Search recorded damage to its database, which restarting it does not repair.
#use say, search
if (indexDamage) { say 'The search database is recorded as damaged, so it will be built again.'; exit 1 }
say 'Windows Search has not recorded a damaged database.'
