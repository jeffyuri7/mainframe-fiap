      * POL1: a consulta da policia na blitz. Precisa responder em
      * menos de 1 s, inclusive de madrugada, durante o lote.
       01  POL1-COMMAREA.
           05  POL1-PEDIDO.
               10  POL1-PLACA              PIC X(7).
           05  POL1-RESPOSTA.
               10  POL1-RETORNO            PIC 9(2).
               10  POL1-SITUACAO           PIC X(20).
               10  POL1-LICENCIADO-ATE     PIC 9(4).
               10  POL1-PONTOS             PIC 9(3).
               10  POL1-MULTAS-ABERTAS     PIC S9(9)V99 COMP-3.
