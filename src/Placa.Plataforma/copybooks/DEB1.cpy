      * DEB1: consulta de debitos do veiculo. A COMMAREA da transacao
      * DEB1 no CICS: o pedido (a placa) e a resposta no mesmo registro.
      * O app do cidadao le esta resposta pelo z/OS Connect (em JSON).
       01  DEB1-COMMAREA.
           05  DEB1-PEDIDO.
               10  DEB1-PLACA              PIC X(7).
           05  DEB1-RESPOSTA.
               10  DEB1-RETORNO            PIC 9(2).
               10  DEB1-RENAVAM            PIC 9(11).
               10  DEB1-PROPRIETARIO       PIC X(30).
               10  DEB1-QTD-DEBITOS        PIC 9(2).
               10  DEB1-DEBITO OCCURS 0 TO 5 TIMES
                       DEPENDING ON DEB1-QTD-DEBITOS.
                   15  DEB1-TIPO           PIC X(4).
                   15  DEB1-EXERCICIO      PIC 9(4).
                   15  DEB1-VALOR          PIC S9(7)V99 COMP-3.
                   15  DEB1-VENCIMENTO     PIC 9(8).
