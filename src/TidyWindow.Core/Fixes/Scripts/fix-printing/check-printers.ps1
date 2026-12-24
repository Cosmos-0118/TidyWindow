# Looks at the print service, stuck documents, and which printer is offline, paused, out of paper or not answering.
#use printing
if (reportSpooler 'enable') { reportPrinters }
finish
