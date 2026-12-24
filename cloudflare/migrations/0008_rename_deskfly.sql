-- The product is now called Deskfly (ADR 0012). The default ad keeps its id; its text changes only if nobody edited it.
UPDATE campaigns SET
  title = 'Use o Deskfly sem pausas',
  body = 'Com a licença do Deskfly, suas sessões de suporte não têm interrupções. Assine pelo site em poucos minutos.'
WHERE id = 'desklume-sem-pausas'
  AND title = 'Use o DeskLume sem pausas'
  AND body = 'Com a licença do DeskLume, suas sessões de suporte não têm interrupções. Assine pelo site em poucos minutos.';
