# Empties the cache Windows uses to share update downloads between PCs. Windows downloads what it needs again.
#use say
DeliveryOptimization\Delete-DeliveryOptimizationCache -Force
say 'Delivery Optimization cache cleared.'
